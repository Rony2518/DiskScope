using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DiskScope.Scanner;
using Microsoft.Win32;

namespace DiskScope;

public partial class MainWindow : Window
{
    private ScanResult? result;
    private CancellationTokenSource? scanCancellation;
    private ManualResetEventSlim? pause;
    private CancellationTokenSource treeCancellation = new();
    private long driveBytes;
    private string sort = "Size";
    private bool descending = true;
    private Button? sortHeader;
    private long run;

    public MainWindow()
    {
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        BuildLegend();
        sortHeader = SizeHeader;
        Loaded += async (_, _) =>
        {
            var loading = Task.Run(() => DriveInfo.GetDrives().Select(DriveChoice.Read).ToArray());
            InitializePhaseFour();
            Drives.ItemsSource = await loading;
            if (Drives.Items.Count > 0)
                Drives.SelectedIndex = 0;
        };
    }

    private async void ScanDriveClick(object sender, RoutedEventArgs e)
    {
        if (Drives.SelectedItem is DriveChoice drive)
            await Scan(drive.Path);
        else
            Status.Text = "Select a drive first.";
    }

    private async void ScanFolderClick(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Select a folder to scan" };
        if (picker.ShowDialog(this) == true)
            await Scan(picker.FolderName);
    }

    private async Task Scan(string path, int? branchId = null)
    {
        if (scanCancellation != null || deleting)
            return;
        cacheLoad?.Cancel();
        var previous = result;
        long generation = ++run;
        using var cancellation = new CancellationTokenSource();
        using var gate = new ManualResetEventSlim(true);
        scanCancellation = cancellation;
        pause = gate;
        SetScanning(true);
        Status.Text = "Starting scan…";
        CurrentPath.Text = path;
        try
        {
            var progress = new Progress<ScanProgress>(p =>
            {
                if (generation != run || scanCancellation != cancellation || !gate.IsSet || cancellation.IsCancellationRequested)
                    return;
                Status.Text = $"{p.Files:N0} files  ·  {p.Folders:N0} folders  ·  {Display.Bytes(p.AllocatedBytes)} on disk  ·  {p.Elapsed:hh\\:mm\\:ss}";
                CurrentPath.Text = p.CurrentPath;
            });
            var started = System.Diagnostics.Stopwatch.StartNew();
            var completed = await new DiskScanner().ScanAsync(path, gate, progress, cancellation.Token);
            var rootError = completed.Skipped.FirstOrDefault(item =>
                item.Path.Equals(completed.RootPath, StringComparison.OrdinalIgnoreCase));
            if (rootError != null)
                throw new IOException($"The scan root could not be read. {rootError.Reason}");
            if (branchId is int id && previous != null)
            {
                var branch = completed;
                completed = await Task.Run(() => previous.ReplaceSubtree(id, branch, cancellation.Token), cancellation.Token);
            }
            else
            {
                driveBytes = await Task.Run(() => ReadVolumeTotal(path));
            }
            cancellation.Token.ThrowIfCancellationRequested();
            ApplyResult(completed, branchId == null ? null : path);
            Status.Text = $"{completed[0].FileCount:N0} files  ·  {Display.Bytes(completed[0].AllocatedBytes)} on disk  ·  " +
                $"{started.Elapsed:hh\\:mm\\:ss}  ·  {completed.Skipped.Count:N0} skipped";
            CurrentPath.Text = branchId == null ? completed.RootPath : $"Refreshed {path}";
            QueueCache(completed);
        }
        catch (OperationCanceledException)
        {
            Status.Text = "Scan canceled.";
            CurrentPath.Text = result?.RootPath ?? path;
        }
        catch (Exception exception)
        {
            Status.Text = "Scan could not finish.";
            CurrentPath.Text = exception.Message;
        }
        finally
        {
            scanCancellation = null;
            pause = null;
            SetScanning(false);
        }
    }

    private static long ReadVolumeTotal(string path)
    {
        try
        {
            return DriveChoice.Read(new DriveInfo(Path.GetPathRoot(path)!)).Total;
        }
        catch (ArgumentException)
        {
            return 0; // DriveInfo does not provide capacity for UNC shares.
        }
    }

    private void SetScanning(bool scanning)
    {
        Drives.IsEnabled = ScanDrive.IsEnabled = ScanFolder.IsEnabled = !scanning && !deleting;
        PauseScan.IsEnabled = CancelScan.IsEnabled = scanning;
        PauseScan.Content = "_Pause";
        Activity.IsIndeterminate = scanning;
        Activity.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
        UpdateFileActions();
    }

    private void PauseClick(object sender, RoutedEventArgs e)
    {
        if (pause == null)
            return;
        if (pause.IsSet)
        {
            pause.Reset();
            PauseScan.Content = "_Resume";
            Activity.IsIndeterminate = false;
            Status.Text = "Scan paused · " + Status.Text;
        }
        else
        {
            pause.Set();
            PauseScan.Content = "_Pause";
            Activity.IsIndeterminate = true;
        }
    }

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        scanCancellation?.Cancel();
        PauseScan.IsEnabled = CancelScan.IsEnabled = false;
        Status.Text = "Canceling scan…";
    }

    private void ResetTree()
    {
        treeCancellation.Cancel();
        treeCancellation.Dispose();
        treeCancellation = new();
        if (result != null)
        {
            var root = new TreeRow(result, 0, 0, LogicalSize.IsChecked == true, driveBytes, sort, descending)
                { Expanded = true };
            Tree.ItemsSource = new[] { root };
            _ = root.LoadAsync(treeCancellation.Token);
        }
    }

    private void SortClick(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        string next = (string)button.Tag;
        descending = next == sort ? !descending : next != "Name";
        sort = next;
        sortHeader = button;
        UpdateHeaders();
        ResetTree();
        _ = RevealSelectionAsync();
    }

    private void SizeModeChanged(object sender, RoutedEventArgs e)
    {
        if (SizeHeader == null)
            return;
        UpdateHeaders();
        ResetTree();
        RefreshMap();
        UpdateAnalysisSizeMode();
        _ = RevealSelectionAsync();
    }

    private void UpdateHeaders()
    {
        if (sortHeader?.Parent is not Grid header)
            return;
        foreach (Button button in header.Children)
        {
            string label = (string)button.Tag switch
            {
                "Size" => LogicalSize.IsChecked == true ? "Logical size" : "Size on disk",
                "Parent" => "% Parent",
                "Drive" => "% Drive",
                "Count" => "Files",
                "Modified" => "Last modified",
                _ => "Name"
            };
            button.Content = label + (button == sortHeader ? descending ? " ↓" : " ↑" : "");
        }
    }

    private async void TreeExpanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem { DataContext: TreeRow row })
            await row.LoadAsync(treeCancellation.Token);
    }

    private void TreeDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: TreeRow { More: { } more } })
        {
            more();
            e.Handled = true;
        }
    }

    private void TreeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Tree.SelectedItem is TreeRow { More: { } more })
        {
            more();
            e.Handled = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        scanCancellation?.Cancel();
        treeCancellation.Cancel();
        treeCancellation.Dispose();
        mapCancellation?.Cancel();
        revealCancellation?.Cancel();
        searchCancellation?.Cancel();
        insightCancellation?.Cancel();
        duplicateCancellation?.Cancel();
        cacheLoad?.Cancel();
        reportCancellation?.Cancel();
        base.OnClosed(e);
    }
}

internal record DriveChoice(string Path, long Total, long Free, string Label)
{
    public static DriveChoice Read(DriveInfo drive)
    {
        try
        {
            return new(drive.Name, drive.TotalSize, drive.TotalFreeSpace, drive.VolumeLabel);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(drive.Name, 0, 0, "");
        }
    }

    public override string ToString() => Total == 0 ? $"{Path}   ·   Space unavailable" :
        $"{Path} {Label}   ·   {Display.Bytes(Total)} total   ·   {Display.Bytes(Total - Free)} used   ·   {Display.Bytes(Free)} free";
}
