using System.Security.AccessControl;
using System.Security.Principal;
using DiskScope.Scanner;

namespace DiskScope.Scanner.Tests;

[TestClass]
public sealed class DiskScannerTests
{
    private string root = null!;
    private readonly DiskScanner scanner = new();

    [TestInitialize]
    public void CreateFixture() =>
        root = Directory.CreateTempSubdirectory("DiskScope-").FullName;

    [TestCleanup]
    public void RemoveFixture() => Directory.Delete(root, recursive: true);

    [TestMethod]
    public async Task EmptyFoldersAreIncludedWithZeroTotals()
    {
        Directory.CreateDirectory(Path.Combine(root, "empty"));
        var result = await scanner.ScanAsync(root);
        Assert.AreEqual(2, result.Count);
        var child = result[result.Children(0).Single()];
        Assert.AreEqual("empty", child.Name);
        Assert.IsTrue(child.IsFolder);
        Assert.AreEqual(0L, result[0].AllocatedBytes);
        Assert.AreEqual(0L, result[0].FileCount);
        Assert.IsEmpty(result.Skipped);
    }

    [TestMethod]
    public async Task JunctionLoopsAndSelectedPathsThroughJunctionsAreSkipped()
    {
        Directory.CreateDirectory(Path.Combine(root, "child"));
        File.WriteAllText(Path.Combine(root, "data.txt"), "data");
        string junction = Path.Combine(root, "loop");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            "cmd.exe", $"/d /c mklink /J \"{junction}\" \"{root}\"")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        })!;
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, await process.StandardError.ReadToEndAsync());

        try
        {
            var result = await scanner.ScanAsync(root);
            Assert.AreEqual(1L, result[0].FileCount);
            Assert.AreEqual(junction, result.Skipped.Single().Path);
            var selected = await scanner.ScanAsync(Path.Combine(junction, "child"));
            Assert.AreEqual(0L, selected[0].FileCount);
            Assert.HasCount(1, selected.Skipped);
        }
        finally
        {
            Directory.Delete(junction);
        }
    }

    [TestMethod]
    public async Task FileSymbolicLinkIsSkipped()
    {
        string target = Path.Combine(root, "data.txt");
        string link = Path.Combine(root, "link.txt");
        File.WriteAllText(target, "data");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (IOException exception) when ((exception.HResult & 0xffff) == 1314)
        {
            Assert.Inconclusive("Creating symbolic links requires Developer Mode or elevation on this host.");
        }

        var result = await scanner.ScanAsync(root);
        Assert.AreEqual(1L, result[0].FileCount);
        Assert.AreEqual(link, result.Skipped.Single().Path);
    }

    [TestMethod]
    public async Task AccessDeniedIsLoggedAndSiblingsAreScanned()
    {
        var denied = Directory.CreateDirectory(Path.Combine(root, "denied"));
        File.WriteAllText(Path.Combine(denied.FullName, "hidden.txt"), "hidden");
        File.WriteAllText(Path.Combine(root, "visible.txt"), "visible");
        var security = denied.GetAccessControl(AccessControlSections.Access);
        var original = security.GetSecurityDescriptorBinaryForm();
        using var identity = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
        denied.SetAccessControl(security);
        try
        {
            var result = await scanner.ScanAsync(root);
            Assert.AreEqual(1L, result[0].FileCount);
            Assert.AreEqual(denied.FullName, result.Skipped.Single().Path);
        }
        finally
        {
            security.SetSecurityDescriptorBinaryForm(original, AccessControlSections.Access);
            denied.SetAccessControl(security);
        }
    }

    [TestMethod]
    public async Task LongPathsAndExclusivelyOpenFilesHaveSizes()
    {
        var parts = Enumerable.Repeat(new string('a', 75), 4).Prepend(root).ToArray();
        string folder = Directory.CreateDirectory(Path.Combine(parts)).FullName;
        string path = Path.Combine(folder, "locked.bin");
        File.WriteAllBytes(path, new byte[10001]);
        using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var result = await scanner.ScanAsync(root);
        Assert.IsGreaterThan(260, path.Length);
        Assert.AreEqual(1L, result[0].FileCount);
        Assert.AreEqual(10001L, result[0].LogicalBytes);
        Assert.IsGreaterThanOrEqualTo(10001L, result[0].AllocatedBytes);
        Assert.AreEqual(path, result.PathOf(Enumerable.Range(0, result.Count).Single(id => !result[id].IsFolder)));
        Assert.IsEmpty(result.Skipped);
    }

    [TestMethod]
    public async Task PausedScanCanResumeOrCancel()
    {
        using var gate = new ManualResetEventSlim(false);
        using var cancellation = new CancellationTokenSource();
        var task = scanner.ScanAsync(root, gate, cancellation: cancellation.Token);
        Assert.AreNotSame(task, await Task.WhenAny(task, Task.Delay(100)));
        gate.Set();
        await task.WaitAsync(TimeSpan.FromSeconds(10));
        gate.Reset();
        var canceled = scanner.ScanAsync(root, gate, cancellation: cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => canceled.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [TestMethod]
    public async Task WideFolderKeepsEveryEntryAndRollsUpTotals()
    {
        int count = Environment.GetEnvironmentVariable("DISKSCOPE_MILLION_FILE_TEST") == "1" ? 1_000_000 : 20_000;
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            using var file = File.Create(Path.Combine(root, $"entry-{i:D7}.bin"));
        });
        var result = await scanner.ScanAsync(root);
        Assert.AreEqual(count + 1, result.Count);
        Assert.AreEqual(count, result.Children(0).Count());
        Assert.AreEqual((long)count, result[0].FileCount);
        Assert.AreEqual(0L, result[0].AllocatedBytes);
        Assert.IsEmpty(result.Skipped);
    }
}
