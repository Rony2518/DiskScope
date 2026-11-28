using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DiskScope.Scanner;

namespace DiskScope;

public partial class MainWindow
{
    private const int SearchPageSize = 250;
    private const int DuplicatesMode = 6;
    private static readonly long[] SearchUnits = [1, 1024, 1024 * 1024, 1024 * 1024 * 1024];
    private CancellationTokenSource? searchCancellation;
    private CancellationTokenSource? insightCancellation;
    private CancellationTokenSource? duplicateCancellation;
    private int[] searchMatches = [];
    private int searchPageIndex;
    private bool clearingSearch;
    private StorageInsights? insights;
    private DuplicateResult? duplicates;
    private string? duplicateStatus;

    private void SearchInputChanged(object sender, TextChangedEventArgs e) => RefreshSearch();
    private void SearchUnitChanged(object sender, SelectionChangedEventArgs e) => RefreshSearch();
    private void SearchDateChanged(object sender, SelectionChangedEventArgs e) => RefreshSearch();

    private void ClearSearchClick(object sender, RoutedEventArgs e)
    {
        clearingSearch = true;
        SearchName.Clear();
        SearchExtension.Clear();
        SearchMinimum.Clear();
        SearchSince.SelectedDate = null;
        SearchBefore.SelectedDate = null;
        clearingSearch = false;
        RefreshSearch();
    }

    private async void RefreshSearch()
    {
        if (clearingSearch || SearchGrid == null)
            return;

        searchCancellation?.Cancel();
        searchMatches = [];
        searchPageIndex = 0;
        ShowSearchPage();
        if (result is not { } scan)
        {
            SearchStatus.Text = "Scan a drive or folder to search its contents.";
            return;
        }

        bool logical = LogicalSize.IsChecked == true;
        string name = SearchName.Text.Trim();
        string extension = SearchExtension.Text.Trim();
        string minimumText = SearchMinimum.Text.Trim();
        var from = SearchSince.SelectedDate;
        var through = SearchBefore.SelectedDate;
        if (name.Length == 0 && extension.Length == 0 && minimumText.Length == 0 && from == null && through == null)
        {
            SearchStatus.Text = "Enter a name, extension, size, or date to search the completed scan.";
            return;
        }

        if (extension.StartsWith("*.", StringComparison.Ordinal))
            extension = extension[1..];
        if (extension.Length > 0 && extension[0] != '.')
            extension = "." + extension;
        if (extension.Length > 0 && (extension == "." || extension.AsSpan(1).Contains('.') ||
            extension.IndexOfAny(['*', '?', '/', '\\']) >= 0))
        {
            SearchStatus.Text = "Enter a single extension such as .zip.";
            return;
        }

        long minimum = 0;
        if (minimumText.Length > 0 && !TrySize(minimumText, SearchUnits[Math.Max(0, SearchUnit.SelectedIndex)], out minimum))
        {
            SearchStatus.Text = "Enter a valid, non-negative minimum size.";
            return;
        }
        if (from > through || from?.Year < 1602 || through?.Year < 1602)
        {
            SearchStatus.Text = "Enter a valid modification date range.";
            return;
        }

        long since = from?.ToFileTime() ?? 0;
        long before = through == DateTime.MaxValue.Date ? long.MaxValue : through?.AddDays(1).ToFileTime() ?? 0;
        var filter = new SearchFilter(name, extension, minimum, since, before);
        using var cancellation = new CancellationTokenSource();
        searchCancellation = cancellation;
        SearchStatus.Text = "Searching…";
        try
        {
            await Task.Delay(175, cancellation.Token);
            var matches = await Task.Run(() => StorageAnalysis.Search(scan, filter, logical, cancellation.Token), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            searchMatches = matches;
            SearchStatus.Text = matches.Length == 0 ? "No matching files or folders." : $"{matches.Length:N0} matches · largest first";
            ShowSearchPage();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (searchCancellation == cancellation)
                searchCancellation = null;
        }
    }

    private void ShowSearchPage()
    {
        int offset = searchPageIndex * SearchPageSize;
        int count = Math.Min(SearchPageSize, searchMatches.Length - offset);
        var scan = result;
        bool logical = LogicalSize.IsChecked == true;
        SearchGrid.ItemsSource = scan == null ? null : searchMatches.AsSpan(offset, count).ToArray()
            .Select(id => StorageAnalysis.Row(scan, id, logical)).ToArray();
        SearchPrevious.IsEnabled = offset > 0;
        SearchNext.IsEnabled = offset + count < searchMatches.Length;
        SearchPage.Text = count == 0 ? "" : $"{offset + 1:N0}–{offset + count:N0} of {searchMatches.Length:N0}";
        if (SearchGrid.Items.Count > 0)
            SearchGrid.ScrollIntoView(SearchGrid.Items[0]);
    }

    private void PreviousSearchPage(object sender, RoutedEventArgs e)
    {
        if (searchPageIndex > 0)
            searchPageIndex--;
        ShowSearchPage();
    }

    private void NextSearchPage(object sender, RoutedEventArgs e)
    {
        if ((searchPageIndex + 1) * SearchPageSize < searchMatches.Length)
            searchPageIndex++;
        ShowSearchPage();
    }

    private async void RefreshInsights()
    {
        insightCancellation?.Cancel();
        insights = null;
        if (result is not { } scan)
            return;
        bool logical = LogicalSize.IsChecked == true;
        using var cancellation = new CancellationTokenSource();
        insightCancellation = cancellation;
        UpdateInsightView();
        try
        {
            var summary = await Task.Run(() => StorageAnalysis.Summarize(scan, logical, cancellation.Token), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            insights = summary;
            UpdateInsightView();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (insightCancellation == cancellation)
                insightCancellation = null;
        }
    }

    private void InsightModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (InsightGrid != null)
            UpdateInsightView();
    }

    private void UpdateInsightView()
    {
        int mode = InsightMode.SelectedIndex;
        bool duplicateMode = mode == DuplicatesMode;
        DuplicateControls.Visibility = duplicateMode ? Visibility.Visible : Visibility.Collapsed;
        RunDuplicates.IsEnabled = result != null && duplicateCancellation == null;
        DuplicateMinimum.IsEnabled = duplicateCancellation == null;
        StopDuplicates.IsEnabled = duplicateCancellation is { IsCancellationRequested: false };

        if (duplicateMode)
        {
            bool logical = LogicalSize.IsChecked == true;
            InsightGrid.ItemsSource = duplicates?.Rows.Select(row =>
                row with { Bytes = UsageMap.Bytes(result![row.Id], logical) }).ToArray();
            InsightStatus.Text = duplicateStatus ?? (result == null ? "Scan a drive or folder to find duplicate files."
                : "Compare files of the same size by SHA-256. Only those candidates are opened.");
            return;
        }

        if (insights is not { } summary)
        {
            InsightGrid.ItemsSource = null;
            InsightStatus.Text = result == null ? "Scan a drive or folder to see its storage insights." : "Calculating storage insights…";
            return;
        }

        (StorageRow[] rows, string description) = mode switch
        {
            1 => (summary.LargestFolders, "Largest folders within the scan. Nested folder totals overlap."),
            2 => (summary.Types, "File-type totals across the scan."),
            3 => (summary.OlderFiles, "At least 100 MiB and last modified a year ago or earlier."),
            4 => (summary.KnownLocations, "Largest matches per known location, up to 20 per category."),
            5 => (summary.Applications, "Up to 100 folder names grouped across Program Files, ProgramData, and AppData."),
            _ => (summary.LargestFiles, "Largest files in the completed scan.")
        };
        InsightGrid.ItemsSource = rows;
        InsightStatus.Text = rows.Length == 0 ? $"No matching entries. {description}" : $"{rows.Length:N0} entries · {description}";
    }

    private async void FindDuplicatesClick(object sender, RoutedEventArgs e)
    {
        if (result is not { } scan || duplicateCancellation != null)
            return;
        if (!TrySize(DuplicateMinimum.Text, SearchUnits[2], out long minimum))
        {
            InsightStatus.Text = "Enter a valid, non-negative minimum in MiB.";
            return;
        }

        duplicates = null;
        using var cancellation = new CancellationTokenSource();
        duplicateCancellation = cancellation;
        bool logical = LogicalSize.IsChecked == true;
        duplicateStatus = "Comparing candidate files…";
        UpdateInsightView();
        try
        {
            var found = await Task.Run(() => DuplicateFinder.Find(scan, Math.Max(1, minimum), logical, cancellation.Token),
                cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            duplicates = found;
            duplicateStatus = $"{found.Groups:N0} matching groups · {found.Checked:N0} files hashed · {found.Skipped:N0} skipped";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (duplicateCancellation == cancellation)
                duplicateStatus = "Duplicate comparison canceled.";
        }
        finally
        {
            if (duplicateCancellation == cancellation)
            {
                duplicateCancellation = null;
                UpdateInsightView();
            }
        }
    }

    private void CancelDuplicatesClick(object sender, RoutedEventArgs e)
    {
        duplicateCancellation?.Cancel();
        duplicateStatus = "Canceling comparison…";
        UpdateInsightView();
    }

    private void ResetAnalysisForScan()
    {
        duplicateCancellation?.Cancel();
        duplicateCancellation = null;
        duplicateStatus = null;
        duplicates = null;
        RefreshSearch();
        RefreshInsights();
    }

    private void UpdateAnalysisSizeMode()
    {
        if (InsightSizeColumn == null)
            return;
        string size = LogicalSize.IsChecked == true ? "Logical size" : "Size on disk";
        SearchSizeColumn.Header = InsightSizeColumn.Header = size;
        RefreshSearch();
        RefreshInsights();
    }

    private static bool TrySize(string input, long multiplier, out long bytes)
    {
        bytes = 0;
        if (!decimal.TryParse(input, NumberStyles.Number, CultureInfo.CurrentCulture, out decimal amount) ||
            amount < 0 || amount > (decimal)long.MaxValue / multiplier)
            return false;
        bytes = (long)decimal.Ceiling(amount * multiplier);
        return true;
    }

    private void SearchSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        SearchReveal.IsEnabled = SearchGrid.SelectedItem is StorageRow { Id: >= 0 };

    private void InsightSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        InsightReveal.IsEnabled = InsightGrid.SelectedItem is StorageRow { Id: >= 0 };

    private void RevealSearchClick(object sender, RoutedEventArgs e) => RevealAnalysisItem(SearchGrid);
    private void RevealInsightClick(object sender, RoutedEventArgs e) => RevealAnalysisItem(InsightGrid);

    private void AnalysisDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: StorageRow })
            RevealAnalysisItem((DataGrid)sender);
    }

    private void AnalysisKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ((DataGrid)sender).SelectedItem is StorageRow { Id: >= 0 })
        {
            RevealAnalysisItem((DataGrid)sender);
            e.Handled = true;
        }
    }

    private async void RevealAnalysisItem(DataGrid grid)
    {
        if (result is not { } scan || grid.SelectedItem is not StorageRow { Id: >= 0 } row)
            return;
        WorkspaceTabs.SelectedItem = TreeTab;
        mapFolder = Math.Max(0, scan[row.Id].ParentId);
        selectedNode = row.Id;
        RefreshMap();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        if (result == scan && selectedNode == row.Id)
            await RevealSelectionAsync();
    }
}
