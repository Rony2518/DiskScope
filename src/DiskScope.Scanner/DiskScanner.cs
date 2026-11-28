using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Channels;

namespace DiskScope.Scanner;

public record ScanProgress(long Files, long Folders, long AllocatedBytes, string CurrentPath, TimeSpan Elapsed);
public record SkippedItem(string Path, string Reason);
public struct ScanNode
{
    public string Name { get; internal init; }
    public int ParentId { get; internal init; }
    public bool IsFolder { get; internal init; }
    public long ModifiedFileTime { get; internal init; }
    public long LogicalBytes { get; internal set; }
    public long AllocatedBytes { get; internal set; }
    public long FileCount { get; internal set; }
    internal int FirstChild, NextSibling;
}

public sealed class ScanResult
{
    private readonly List<ScanNode> nodes;
    public string RootPath { get; }
    public IReadOnlyList<SkippedItem> Skipped { get; }
    public int Count => nodes.Count;

    internal ScanResult(string path, List<ScanNode> nodes, IReadOnlyList<SkippedItem> skipped)
        => (RootPath, this.nodes, Skipped) = (path, nodes, skipped);

    public ScanNode this[int id] => nodes[id];

    public IEnumerable<int> Children(int id)
    {
        for (int child = nodes[id].FirstChild; child >= 0; child = nodes[child].NextSibling)
            yield return child;
    }

    public string PathOf(int id)
    {
        var parts = new Stack<string>();
        while (id > 0)
        {
            parts.Push(nodes[id].Name);
            id = nodes[id].ParentId;
        }
        return parts.Count == 0 ? RootPath : Path.Join(RootPath, string.Join(Path.DirectorySeparatorChar, parts));
    }

    public int? FindPath(string path)
    {
        if (path.Equals(RootPath, StringComparison.OrdinalIgnoreCase))
            return 0;
        string prefix = Path.EndsInDirectorySeparator(RootPath) ? RootPath : RootPath + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        int folder = 0;
        foreach (string part in path[prefix.Length..].Split(Path.DirectorySeparatorChar))
        {
            int item = Children(folder).FirstOrDefault(id => nodes[id].Name.Equals(part, StringComparison.OrdinalIgnoreCase), -1);
            if (item < 0)
                return null;
            folder = item;
        }
        return folder;
    }

    public ScanResult ReplaceSubtree(int id, ScanResult? replacement, CancellationToken cancellation = default)
    {
        if (id == 0)
        {
            if (replacement == null)
                throw new ArgumentException("The scan root cannot be removed.", nameof(id));
            return replacement;
        }

        string path = PathOf(id);
        if (replacement != null && !path.Equals(replacement.RootPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The replacement scan must have the selected folder as its root.", nameof(replacement));

        var remap = new int[Count];
        var updated = new List<ScanNode>(Count);
        for (int old = 0; old < Count; old++)
        {
            if ((old & 4095) == 0)
                cancellation.ThrowIfCancellationRequested();
            var node = nodes[old];
            int parent = old == 0 ? -1 : remap[node.ParentId];
            if (old > 0 && (old == id || parent < 0))
            {
                remap[old] = -1;
                if (old == id && replacement != null)
                {
                    int offset = updated.Count;
                    for (int child = 0; child < replacement.Count; child++)
                    {
                        if ((child & 4095) == 0)
                            cancellation.ThrowIfCancellationRequested();
                        var entry = replacement[child];
                        AddNode(updated, entry, child == 0 ? parent : offset + entry.ParentId,
                            child == 0 ? node.Name : entry.Name);
                    }
                }
                continue;
            }
            remap[old] = updated.Count;
            AddNode(updated, node, parent, node.Name);
        }
        RollUp(updated, cancellation);
        string prefix = Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        var skipped = Skipped.Where(item => !item.Path.Equals(path, StringComparison.OrdinalIgnoreCase) &&
            !item.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        return new(RootPath, updated, skipped.Concat(replacement?.Skipped ?? []).ToArray());
    }

    internal static void AddNode(List<ScanNode> nodes, ScanNode source, int parent, string name)
    {
        int id = nodes.Count;
        int sibling = -1;
        if (parent >= 0)
        {
            var ancestor = nodes[parent];
            sibling = ancestor.FirstChild;
            ancestor.FirstChild = id;
            nodes[parent] = ancestor;
        }
        nodes.Add(new() { Name = name, ParentId = parent, IsFolder = source.IsFolder,
            ModifiedFileTime = source.ModifiedFileTime, FirstChild = -1, NextSibling = sibling,
            LogicalBytes = source.IsFolder ? 0 : source.LogicalBytes,
            AllocatedBytes = source.IsFolder ? 0 : source.AllocatedBytes, FileCount = source.IsFolder ? 0 : 1 });
    }

    internal static void RollUp(List<ScanNode> nodes, CancellationToken cancellation)
    {
        for (int id = nodes.Count - 1; id > 0; id--)
        {
            if ((id & 4095) == 0)
                cancellation.ThrowIfCancellationRequested();
            var node = nodes[id];
            var parent = nodes[node.ParentId];
            parent.LogicalBytes += node.LogicalBytes;
            parent.AllocatedBytes += node.AllocatedBytes;
            parent.FileCount += node.FileCount;
            nodes[node.ParentId] = parent;
        }
        cancellation.ThrowIfCancellationRequested();
    }
}

public sealed class DiskScanner
{
    public Task<ScanResult> ScanAsync(string path, ManualResetEventSlim? pause = null,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellation = default) =>
        Task.Run(() => RunAsync(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), pause,
            progress, cancellation), cancellation);

    private static async Task<ScanResult> RunAsync(string root, ManualResetEventSlim? pause,
        IProgress<ScanProgress>? progress, CancellationToken cancellation)
    {
        var clock = Stopwatch.StartNew();
        var nodes = new List<ScanNode> { new() { Name = root, ParentId = -1, FirstChild = -1, IsFolder = true } };
        var skipped = new ConcurrentQueue<SkippedItem>();
        var work = Channel.CreateUnbounded<(int Id, string Path)>();
        string current = root;
        long files = 0, folders = 0, allocated = 0, lastReport = -150;
        int pending = 1;
        try
        {
            var directory = new DirectoryInfo(root);
            for (DirectoryInfo? ancestor = directory; ancestor != null; ancestor = ancestor.Parent)
            {
                if ((File.GetAttributes(ancestor.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The selected path crosses a symbolic link, junction, or mount point.");
            }
            nodes[0] = new() { Name = root, ParentId = -1, FirstChild = -1, IsFolder = true,
                ModifiedFileTime = directory.LastWriteTimeUtc.ToFileTimeUtc() };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(root, nodes, [new(root, exception.Message)]);
        }

        work.Writer.TryWrite((0, root));

        void Report(bool force = false)
        {
            long now = clock.ElapsedMilliseconds;
            long previous = Interlocked.Read(ref lastReport);
            if (force || (now - previous >= 150 &&
                Interlocked.CompareExchange(ref lastReport, now, previous) == previous))
            {
                progress?.Report(new(Interlocked.Read(ref files), Interlocked.Read(ref folders),
                    Interlocked.Read(ref allocated), Volatile.Read(ref current), clock.Elapsed));
            }
        }

        async Task Worker()
        {
            var buffer = new byte[64 * 1024];
            await foreach (var (id, path) in work.Reader.ReadAllAsync(cancellation))
            {
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    pause?.Wait(cancellation);
                    Volatile.Write(ref current, path);
                    Interlocked.Increment(ref folders);
                    Report();
                    foreach (var batch in NativeDirectory.Read(path, buffer))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        pause?.Wait(cancellation);
                        long batchFiles = 0, batchBytes = 0;
                        lock (nodes)
                        {
                            var parent = nodes[id];
                            foreach (var entry in batch)
                            {
                                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                                {
                                    skipped.Enqueue(new(Path.Join(path, entry.Name), "Reparse point skipped."));
                                    continue;
                                }

                                bool folder = (entry.Attributes & FileAttributes.Directory) != 0;
                                int child = nodes.Count;
                                long bytes = folder ? 0 : Math.Max(0, entry.Allocated);
                                nodes.Add(new() { Name = entry.Name, ParentId = id, IsFolder = folder,
                                    ModifiedFileTime = entry.Modified, FirstChild = -1, NextSibling = parent.FirstChild,
                                    LogicalBytes = folder ? 0 : Math.Max(0, entry.Logical),
                                    AllocatedBytes = bytes, FileCount = folder ? 0 : 1 });
                                parent.FirstChild = child;
                                if (folder)
                                {
                                    Interlocked.Increment(ref pending);
                                    work.Writer.TryWrite((child, Path.Join(path, entry.Name)));
                                }
                                else
                                {
                                    batchFiles++;
                                    batchBytes += bytes;
                                }
                            }
                            nodes[id] = parent;
                        }
                        Interlocked.Add(ref files, batchFiles);
                        Interlocked.Add(ref allocated, batchBytes);
                        Report();
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
                {
                    skipped.Enqueue(new(path, exception.Message));
                }
                finally
                {
                    if (Interlocked.Decrement(ref pending) == 0)
                        work.Writer.TryComplete();
                }
            }
        }

        var workers = Enumerable.Range(0, Math.Clamp(Environment.ProcessorCount, 2, 8))
            .Select(_ => Task.Run(Worker, cancellation));
        await Task.WhenAll(workers).ConfigureAwait(false);
        ScanResult.RollUp(nodes, cancellation);
        Report(true);
        return new(root, nodes, skipped.ToArray());
    }
}
