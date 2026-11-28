using System.IO;
using DiskScope.Scanner;

namespace DiskScope;

internal sealed record SearchFilter(string Name, string Extension, long Minimum, long Since, long Before)
{
    public bool Includes(ScanNode node, long bytes) =>
        bytes >= Minimum &&
        (Since == 0 || node.ModifiedFileTime >= Since) &&
        (Before == 0 || node.ModifiedFileTime > 0 && node.ModifiedFileTime < Before) &&
        (Name.Length == 0 || node.Name.Contains(Name, StringComparison.OrdinalIgnoreCase)) &&
        (Extension.Length == 0 || !node.IsFolder &&
            Path.GetExtension(node.Name.AsSpan()).Equals(Extension, StringComparison.OrdinalIgnoreCase));
}

internal sealed record StorageRow(int Id, string Name, long Bytes, long Count, long Modified, string Path, string Detail = "")
{
    public string Size => Display.Bytes(Bytes);
    public string Items => Count.ToString("N0");
    public string ModifiedText => Modified > 0 ? DateTime.FromFileTime(Modified).ToString("yyyy-MM-dd HH:mm") : "";
}

internal sealed record StorageInsights(
    StorageRow[] LargestFiles, StorageRow[] LargestFolders, StorageRow[] Types,
    StorageRow[] OlderFiles, StorageRow[] KnownLocations, StorageRow[] Applications);

internal static class StorageAnalysis
{
    internal const long OldFileMinimum = 100L * 1024 * 1024;

    public static int[] Search(ScanResult scan, SearchFilter filter, bool logical, CancellationToken cancellation)
    {
        var matches = new List<int>();
        for (int id = 1; id < scan.Count; id++)
        {
            if ((id & 4095) == 0)
                cancellation.ThrowIfCancellationRequested();
            var node = scan[id];
            if (filter.Includes(node, UsageMap.Bytes(node, logical)))
                matches.Add(id);
        }

        matches.Sort((a, b) =>
        {
            int order = UsageMap.Bytes(scan[b], logical).CompareTo(UsageMap.Bytes(scan[a], logical));
            return order == 0 ? a.CompareTo(b) : order;
        });
        cancellation.ThrowIfCancellationRequested();
        return matches.ToArray();
    }

    public static StorageInsights Summarize(ScanResult scan, bool logical, CancellationToken cancellation)
    {
        var files = new Largest(50);
        var folders = new Largest(50);
        var older = new Largest(50);
        var types = new Dictionary<string, (long Bytes, long Count)>();
        var known = new Dictionary<string, Largest>();
        var apps = new Dictionary<string, (long Bytes, long Count, List<int> Locations)>(StringComparer.OrdinalIgnoreCase);
        var locations = new KnownLocations();
        long cutoff = DateTime.Now.AddYears(-1).ToFileTime();
        for (int id = 0; id < scan.Count; id++)
        {
            if ((id & 4095) == 0)
                cancellation.ThrowIfCancellationRequested();
            var node = scan[id];
            long bytes = UsageMap.Bytes(node, logical);
            if (node.IsFolder)
            {
                if (id != 0)
                    folders.Add(id, bytes);
                if (id != 0 && locations.CouldBeApplicationParent(scan[node.ParentId].Name) &&
                    locations.IsApplicationParent(scan.PathOf(node.ParentId)))
                {
                    if (!apps.TryGetValue(node.Name, out var group))
                        group.Locations = [];
                    group.Locations.Add(id);
                    apps[node.Name] = (group.Bytes + bytes, group.Count + node.FileCount, group.Locations);
                }
            }
            else
            {
                files.Add(id, bytes);
                string type = FileType(node.Name);
                types.TryGetValue(type, out var group);
                types[type] = (group.Bytes + bytes, group.Count + 1);
                if (bytes >= OldFileMinimum && node.ModifiedFileTime > 0 && node.ModifiedFileTime <= cutoff)
                    older.Add(id, bytes);
            }

            string? category = locations.Match(scan, id, node);
            if (category != null)
            {
                if (!known.TryGetValue(category, out var matches))
                    known.Add(category, matches = new(20));
                matches.Add(id, bytes);
            }
        }

        StorageRow[] Rows(Largest list) => list.Ids().Select(id => Row(scan, id, logical)).ToArray();
        long total = UsageMap.Bytes(scan[0], logical);
        var typeRows = types.OrderByDescending(group => group.Value.Bytes).ThenBy(group => group.Key)
            .Select(group => new StorageRow(-1, group.Key, group.Value.Bytes, group.Value.Count, 0, "",
                total == 0 ? "—" : ((double)group.Value.Bytes / total).ToString("P2") + " of scan")).ToArray();
        var knownRows = known.SelectMany(group => group.Value.Ids().Select(id => Row(scan, id, logical) with { Detail = group.Key }))
            .OrderByDescending(row => row.Bytes).ToArray();
        var appRows = apps.OrderByDescending(group => group.Value.Bytes).ThenBy(group => group.Key).Take(100)
            .Select(group =>
            {
                int primary = group.Value.Locations.MaxBy(id => UsageMap.Bytes(scan[id], logical));
                int count = group.Value.Locations.Count;
                return new StorageRow(primary, group.Key, group.Value.Bytes, group.Value.Count, 0, scan.PathOf(primary),
                    count == 1 ? "1 location" : $"{count:N0} locations · largest shown");
            }).ToArray();
        return new(Rows(files), Rows(folders), typeRows, Rows(older), knownRows, appRows);
    }

    internal static StorageRow Row(ScanResult scan, int id, bool logical)
    {
        var node = scan[id];
        return new(id, node.Name, UsageMap.Bytes(node, logical), node.FileCount, node.ModifiedFileTime, scan.PathOf(id));
    }

    private static string FileType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".msi" or ".msp" or ".msix" or ".appx" or ".appxbundle" or ".msixbundle" => "Installers and packages",
        ".log" or ".etl" => "Logs and traces",
        ".tmp" or ".temp" => "Temporary files",
        ".vhd" or ".vhdx" or ".vmdk" or ".vdi" => "Virtual disks",
        var extension => UsagePalette.Label(UsageMap.ClassifyExtension(extension))
    };

    private sealed class Largest(int limit)
    {
        private readonly PriorityQueue<int, (long Bytes, int Tie)> queue = new();

        public void Add(int id, long bytes)
        {
            var rank = (bytes, -id);
            if (queue.Count < limit)
                queue.Enqueue(id, rank);
            else
                queue.EnqueueDequeue(id, rank);
        }

        public IEnumerable<int> Ids() => queue.UnorderedItems.OrderByDescending(item => item.Priority).Select(item => item.Element);
    }
}

internal sealed class KnownLocations
{
    private static readonly StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
    private readonly string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private readonly string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    private readonly HashSet<string> appRoots = new(
        new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) }
            .Where(path => path.Length > 0), StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> appRootNames;

    private readonly string[] browserRoots = ["\\Google\\Chrome\\User Data\\", "\\Microsoft\\Edge\\User Data\\",
        "\\BraveSoftware\\Brave-Browser\\User Data\\", "\\Chromium\\User Data\\", "\\Mozilla\\Firefox\\Profiles\\",
        "\\Opera Software\\", "\\Vivaldi\\User Data\\"];

    public KnownLocations()
    {
        appRootNames = new(appRoots.Select(Path.GetFileName)!, StringComparer.OrdinalIgnoreCase)
            { "Local", "LocalLow", "Roaming" };
    }

    public bool CouldBeApplicationParent(string name) =>
        appRootNames.Contains(Path.GetFileName(Path.TrimEndingDirectorySeparator(name)));

    public bool IsApplicationParent(string path) =>
        appRoots.Contains(path) || path.EndsWith("\\AppData\\Local", IgnoreCase) ||
        path.EndsWith("\\AppData\\LocalLow", IgnoreCase) || path.EndsWith("\\AppData\\Roaming", IgnoreCase);

    public string? Match(ScanResult scan, int id, ScanNode node)
    {
        string name = id == 0 ? Path.GetFileName(Path.TrimEndingDirectorySeparator(scan.RootPath)) : node.Name;
        if (node.IsFolder)
        {
            if (name.Equals("node_modules", IgnoreCase))
                return "Node.js dependencies";
            if (name.Equals("$Recycle.Bin", IgnoreCase) && IsAtVolumeRoot(scan.PathOf(id)))
                return "Recycle Bin";
            if (name.Equals("SoftwareDistribution", IgnoreCase) && AtWindows(scan.PathOf(id), "SoftwareDistribution"))
                return "Windows Update cache";
            if (name.Equals("WinSxS", IgnoreCase) && AtWindows(scan.PathOf(id), "WinSxS"))
                return "Windows component store";
            if (name.Equals(Path.GetFileName(temp), IgnoreCase) || name.Equals("Temp", IgnoreCase))
            {
                string path = scan.PathOf(id);
                if (AtWindows(path, "Temp"))
                    return "Windows temporary files";
                if (temp.Equals(path, IgnoreCase))
                    return "User temporary files";
            }
            if (name.Equals("Cache", IgnoreCase) || name.Equals("Code Cache", IgnoreCase) ||
                name.Equals("GPUCache", IgnoreCase) || name.Equals("cache2", IgnoreCase))
            {
                string path = scan.PathOf(id);
                if (browserRoots.Any(root => path.Contains(root, IgnoreCase)))
                    return "Browser cache";
            }
        }
        else
        {
            if ((name.Equals("pagefile.sys", IgnoreCase) || name.Equals("swapfile.sys", IgnoreCase)) &&
                IsAtVolumeRoot(scan.PathOf(id)))
                return "Windows paging file";
            if (name.Equals("hiberfil.sys", IgnoreCase) && IsAtVolumeRoot(scan.PathOf(id)))
                return "Windows hibernation file";
            if (name.EndsWith(".vhdx", IgnoreCase) || name.EndsWith(".vhd", IgnoreCase) || name.Equals("Docker.raw", IgnoreCase))
            {
                string path = scan.PathOf(id);
                if (path.Contains("\\Docker\\", IgnoreCase) || name.StartsWith("docker", IgnoreCase))
                    return "Docker virtual disk";
                if (name.Equals("ext4.vhdx", IgnoreCase) || path.Contains("\\WSL\\", IgnoreCase))
                    return "WSL virtual disk";
            }
        }
        return null;
    }

    private bool AtWindows(string path, string name)
    {
        string? root = Path.GetPathRoot(path);
        return (windows.Length > 0 && path.Equals(Path.Join(windows, name), IgnoreCase)) ||
            (root != null && path.Equals(Path.Join(root, "Windows", name), IgnoreCase));
    }

    private static bool IsAtVolumeRoot(string path) => string.Equals(Path.GetDirectoryName(path), Path.GetPathRoot(path), IgnoreCase);
}
