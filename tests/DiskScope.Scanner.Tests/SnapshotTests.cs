using DiskScope.Scanner;

namespace DiskScope.Scanner.Tests;

[TestClass]
public sealed class SnapshotTests
{
    [TestMethod]
    public async Task RefreshAndRemoveReplaceOnlyTheChosenSubtree()
    {
        string directory = Directory.CreateTempSubdirectory("DiskScope-snapshot-").FullName;
        try
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "refresh")).FullName;
            string original = Path.Combine(folder, "original.txt");
            string newer = Path.Combine(folder, "newer.txt");
            string sibling = Path.Combine(directory, "sibling.txt");
            File.WriteAllText(original, "original");
            File.WriteAllText(sibling, "sibling");

            var scanner = new DiskScanner();
            var baseline = await scanner.ScanAsync(directory);
            int branch = baseline.FindPath(folder)!.Value;
            File.Delete(original);
            File.WriteAllText(newer, "new!");
            File.AppendAllText(sibling, " changed during the partial scan");
            var partial = await scanner.ScanAsync(folder);

            var merged = baseline.ReplaceSubtree(branch, partial);
            Assert.IsNull(merged.FindPath(original));
            Assert.IsNotNull(merged.FindPath(newer));
            Assert.AreEqual(7L, merged[merged.FindPath(sibling)!.Value].LogicalBytes);
            Assert.AreEqual(11L, merged[0].LogicalBytes);
            Assert.AreEqual(2L, merged[0].FileCount);
            var removed = merged.ReplaceSubtree(merged.FindPath(folder)!.Value, null);
            Assert.IsNull(removed.FindPath(folder));
            Assert.IsNull(removed.FindPath(newer));
            Assert.AreEqual(7L, removed[0].LogicalBytes);
            Assert.AreEqual(1L, removed[0].FileCount);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public async Task CacheRoundTripsAndCanceledWritesKeepTheLastSnapshot()
    {
        string directory = Directory.CreateTempSubdirectory("DiskScope-cache-").FullName;
        try
        {
            string root = Directory.CreateDirectory(Path.Combine(directory, "root")).FullName;
            string item = Path.Combine(root, "sample.bin");
            string cache = Path.Combine(directory, "last-scan.bin");
            File.WriteAllBytes(item, new byte[10001]);
            var scanner = new DiskScanner();
            var result = await scanner.ScanAsync(root);
            ScanCache.Save(cache, result, 98_765);
            var reopened = ScanCache.Load(cache);
            Assert.AreEqual(98_765L, reopened.VolumeSize);
            Assert.AreEqual(result.Count, reopened.Result.Count);
            Assert.AreEqual(result[0].AllocatedBytes, reopened.Result[0].AllocatedBytes);
            Assert.AreEqual(10001L, reopened.Result[reopened.Result.FindPath(item)!.Value].LogicalBytes);

            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Assert.Throws<OperationCanceledException>(() => ScanCache.Save(cache, result, 0, cancellation.Token));
            Assert.AreEqual(98_765L, ScanCache.Load(cache).VolumeSize);
            File.WriteAllBytes(cache, [1, 2, 3]);
            Assert.Throws<EndOfStreamException>(() => ScanCache.Load(cache));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
