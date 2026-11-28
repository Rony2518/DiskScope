using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using DiskScope.Scanner;

namespace DiskScope;

internal sealed record DuplicateResult(StorageRow[] Rows, int Groups, int Checked, int Skipped);

internal static class DuplicateFinder
{
    public static DuplicateResult Find(ScanResult scan, long minimum, bool logical, CancellationToken cancellation)
    {
        var firstBySize = new Dictionary<long, int>();
        var repeated = new Dictionary<long, List<int>>();
        for (int id = 1; id < scan.Count; id++)
        {
            if ((id & 4095) == 0)
                cancellation.ThrowIfCancellationRequested();
            var node = scan[id];
            long size = node.LogicalBytes;
            if (node.IsFolder || size < minimum)
                continue;
            if (repeated.TryGetValue(size, out var group))
                group.Add(id);
            else if (!firstBySize.TryAdd(size, id))
                repeated.Add(size, [firstBySize[size], id]);
        }

        var duplicates = new List<List<int>>();
        int examined = 0, skipped = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var group in repeated.Values)
            {
                var hashes = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                foreach (int id in group)
                {
                    cancellation.ThrowIfCancellationRequested();
                    try
                    {
                        var node = scan[id];
                        string hash = Hash(scan.PathOf(id), node, hasher, buffer, cancellation);
                        examined++;
                        if (!hashes.TryGetValue(hash, out var matching))
                            hashes.Add(hash, matching = []);
                        matching.Add(id);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        hasher.GetHashAndReset();
                        skipped++;
                    }
                }
                duplicates.AddRange(hashes.Values.Where(matches => matches.Count > 1));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }

        var rows = duplicates.OrderByDescending(group => (decimal)scan[group[0]].LogicalBytes * (group.Count - 1))
            .ThenBy(group => group[0])
            .SelectMany((group, index) => group.Select(id =>
                StorageAnalysis.Row(scan, id, logical) with { Detail = $"Group {index + 1:N0} · {group.Count:N0} copies" }))
            .ToArray();
        cancellation.ThrowIfCancellationRequested();
        return new(rows, duplicates.Count, examined, skipped);
    }

    private static string Hash(string path, ScanNode expected, IncrementalHash hasher, byte[] buffer,
        CancellationToken cancellation)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The file is now a reparse point.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1, FileOptions.SequentialScan);
        var info = new FileInfo(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || stream.Length != expected.LogicalBytes ||
            info.LastWriteTimeUtc.ToFileTimeUtc() != expected.ModifiedFileTime)
            throw new IOException("The file changed after DiskScope scanned it.");

        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            hasher.AppendData(buffer.AsSpan(0, read));
        }
        return Convert.ToHexString(hasher.GetHashAndReset());
    }
}
