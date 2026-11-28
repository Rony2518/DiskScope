using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DiskScope.Scanner;
using Microsoft.Win32;

namespace DiskScope;

public partial class MainWindow
{
    private static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskScope");
    private static readonly string CachePath = Path.Combine(DataFolder, "last-scan.bin");
    private static readonly string ThemePath = Path.Combine(DataFolder, "theme.txt");
    private Task cacheWrite = Task.CompletedTask;
    private CancellationTokenSource? cacheLoad;
    private CancellationTokenSource? reportCancellation;
    private bool waitingToClose;
    private bool readingTheme;
    private ResourceDictionary? lightPalette;

    private void InitializePhaseFour()
    {
        InitializeElevation();
        readingTheme = true;
        try
        {
            if (File.Exists(ThemePath) && File.ReadAllText(ThemePath).Trim() == "light")
                ThemeChoice.SelectedIndex = 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        finally
        {
            readingTheme = false;
        }
        UpdateFileActions();
        if (File.Exists(CachePath))
            _ = OpenCachedScan();
    }

    private void ApplyResult(ScanResult completed, string? focusPath = null)
    {
        result = completed;
        selectedNode = focusPath == null ? null : completed.FindPath(focusPath);
        mapFolder = selectedNode is int id ? completed[id].IsFolder ? id : completed[id].ParentId : 0;
        SkippedGrid.ItemsSource = completed.Skipped;
        SkippedTab.Header = $"_Skipped ({completed.Skipped.Count:N0})";
        ResetTree();
        RefreshMap();
        ResetAnalysisForScan();
        UpdateFileActions();
        if (selectedNode != null)
            _ = RevealSelectionAsync();
    }

    private void UpdateFileActions()
    {
        if (ExportReport == null || ReopenScan == null)
            return;
        ExportReport.IsEnabled = result != null && reportCancellation == null && !deleting;
        ReopenScan.IsEnabled = File.Exists(CachePath) && scanCancellation == null && !deleting && cacheLoad == null;
    }

    private async void ReopenScanClick(object sender, RoutedEventArgs e) => await OpenCachedScan();

    private async Task OpenCachedScan()
    {
        if (scanCancellation != null || deleting || cacheLoad != null)
            return;

        using var cancellation = new CancellationTokenSource();
        cacheLoad = cancellation;
        UpdateFileActions();
        try
        {
            var cached = await Task.Run(() => ScanCache.Load(CachePath, cancellation.Token), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            driveBytes = cached.VolumeSize;
            ApplyResult(cached.Result);
            Status.Text = $"Cached scan · {cached.Result[0].FileCount:N0} files · {Display.Bytes(cached.Result[0].AllocatedBytes)} on disk";
            CurrentPath.Text = $"{cached.Result.RootPath}  ·  Saved {cached.SavedAtUtc.ToLocalTime():g}";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or FormatException)
        {
            Status.Text = "The saved scan could not be opened.";
            CurrentPath.Text = exception.Message;
        }
        finally
        {
            cacheLoad = null;
            UpdateFileActions();
        }
    }

    private void QueueCache(ScanResult snapshot)
    {
        long volume = driveBytes;
        var previous = cacheWrite;
        cacheWrite = SaveAfterPrevious();
        async Task SaveAfterPrevious()
        {
            await previous;
            try
            {
                await Task.Run(() => ScanCache.Save(CachePath, snapshot, volume));
                ReopenScan.ToolTip = null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                ReopenScan.ToolTip = $"The last scan could not be saved. {exception.Message}";
            }
            UpdateFileActions();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (deleting)
        {
            e.Cancel = true;
            return;
        }
        if (e.Cancel || cacheWrite.IsCompleted)
            return;
        e.Cancel = true;
        if (!waitingToClose)
            WaitForCacheBeforeClosing();
    }

    private async void WaitForCacheBeforeClosing()
    {
        waitingToClose = true;
        try
        {
            while (!cacheWrite.IsCompleted)
                await cacheWrite;
        }
        finally
        {
            waitingToClose = false;
        }
        Close();
    }

    private async void ExportReportClick(object sender, RoutedEventArgs e)
    {
        if (result is not { } snapshot || reportCancellation != null)
            return;
        var dialog = new SaveFileDialog
        {
            Title = "Export DiskScope report", FileName = "DiskScope-report", AddExtension = true,
            Filter = "CSV report (*.csv)|*.csv|JSON report (*.json)|*.json|HTML report (*.html)|*.html"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        using var cancellation = new CancellationTokenSource();
        reportCancellation = cancellation;
        ExportReport.Content = "Exporting…";
        UpdateFileActions();
        try
        {
            await Task.Run(() => ScanReport.Write(dialog.FileName, snapshot, cancellation.Token), cancellation.Token);
            if (!cancellation.IsCancellationRequested)
                MessageBox.Show(this, $"Report saved to\n{dialog.FileName}", "DiskScope", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowActionError("Could not export the report.", exception);
        }
        finally
        {
            reportCancellation = null;
            ExportReport.Content = "_Export report…";
            UpdateFileActions();
        }
    }

    private void ThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Legend == null || ThemeChoice == null)
            return;
        bool light = ThemeChoice.SelectedIndex == 1;
        if (light)
        {
            lightPalette ??= new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/DiskScope;component/LightPalette.xaml", UriKind.Absolute)
            };
            if (!Resources.MergedDictionaries.Contains(lightPalette))
                Resources.MergedDictionaries.Add(lightPalette);
        }
        else if (lightPalette != null)
        {
            Resources.MergedDictionaries.Remove(lightPalette);
        }
        // Target the same pinned WPF Fluent theme API used by the window markup.
#pragma warning disable WPF0001
        ThemeMode = light ? System.Windows.ThemeMode.Light : System.Windows.ThemeMode.Dark;
#pragma warning restore WPF0001
        Legend.Children.Clear();
        BuildLegend();
        if (result != null)
        {
            BuildBreadcrumbs();
            DrawChart();
        }
        if (!readingTheme)
        {
            try
            {
                Directory.CreateDirectory(DataFolder);
                File.WriteAllText(ThemePath, light ? "light" : "dark");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}
