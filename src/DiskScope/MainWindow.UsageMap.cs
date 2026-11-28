using System.Windows;
using System.IO;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace DiskScope;

public partial class MainWindow
{
    private int mapFolder;
    private int? selectedNode;
    private bool revealingSelection;
    private CancellationTokenSource? mapCancellation;
    private CancellationTokenSource? revealCancellation;
    private UsageMapIndex? mapIndex;
    private int renderedFolder = -1;
    private readonly Dictionary<int, Button> tileButtons = [];

    private void BuildLegend()
    {
        foreach (var kind in Enum.GetValues<TileKind>())
        {
            var entry = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 0, 14, 0) };
            entry.Children.Add(new Border
            {
                Width = 9, Height = 9, Background = UsagePalette.Fill(kind), CornerRadius = new(2),
                Margin = new(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center
            });
            entry.Children.Add(new TextBlock
            {
                Text = UsagePalette.Label(kind), FontSize = 11, Foreground = (Brush)FindResource("MutedBrush")
            });
            Legend.Children.Add(entry);
        }
    }

    private async void RefreshMap()
    {
        mapCancellation?.Cancel();
        if (result == null)
            return;

        var scan = result;
        int folder = mapFolder;
        bool logical = LogicalSize.IsChecked == true;
        using var cancellation = new CancellationTokenSource();
        mapCancellation = cancellation;
        renderedFolder = -1;
        mapIndex = null;
        BuildBreadcrumbs();
        DrawChart();
        MapMessage.Text = "Preparing disk map…";
        try
        {
            var data = await Task.Run(() => new UsageMapIndex(scan, folder, logical, cancellation.Token),
                cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            mapIndex = data;
            renderedFolder = folder;
            DrawChart();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (mapCancellation == cancellation)
                mapCancellation = null;
        }
    }

    private void BuildBreadcrumbs()
    {
        Breadcrumbs.Children.Clear();
        var scan = result!;
        var path = new Stack<int>();
        for (int id = mapFolder; id >= 0; id = scan[id].ParentId)
            path.Push(id);
        while (path.TryPop(out int id))
        {
            if (Breadcrumbs.Children.Count != 0)
                Breadcrumbs.Children.Add(new TextBlock { Text = "›", Margin = new(0, 0, 4, 0) });
            int destination = id;
            var button = new Button
            {
                Content = new TextBlock { Text = CompactName(id), TextTrimming = TextTrimming.CharacterEllipsis },
                Margin = new(0, 0, 4, 0), Padding = new(7, 2, 7, 2), MaxWidth = 205,
                ToolTip = scan.PathOf(id),
                BorderBrush = id == mapFolder ? (Brush)FindResource("AccentBrush") : Brushes.Transparent
            };
            button.Click += (_, _) => NavigateMap(destination);
            Breadcrumbs.Children.Add(button);
        }
        _ = Dispatcher.InvokeAsync(BreadcrumbScroll.ScrollToRightEnd, DispatcherPriority.Loaded);
    }

    private void ChartModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (result != null)
            DrawChart();
    }

    private void DrawChart()
    {
        Map.ItemsSource = null;
        Bars.Children.Clear();
        tileButtons.Clear();
        bool bars = ChartMode.SelectedIndex == 1;
        Map.Visibility = bars ? Visibility.Collapsed : Visibility.Visible;
        BarsScroll.Visibility = bars ? Visibility.Visible : Visibility.Collapsed;
        MapMessage.Visibility = mapIndex is { Count: > 0 } ? Visibility.Collapsed : Visibility.Visible;
        MapMessage.Text = renderedFolder == -1 ? "Preparing disk map…" : "This folder is empty.";
        if (mapIndex is { Count: > 0 } index)
        {
            if (bars)
            {
                var top = index.ReadTop().ToList();
                if (selectedNode is int selected && index.FindBand(selected) >= 0 && !top.Any(tile => tile.Id == selected))
                    top.Add(index.Tile(selected));
                foreach (var tile in top)
                    Bars.Children.Add(CreateTile(tile, top[0].Bytes > 0 ? (double)tile.Bytes / top[0].Bytes : 0));
                BarsScroll.ScrollToTop();
            }
            else
            {
                Map.ItemsSource = Enumerable.Range(0, index.BandCount).ToArray();
                RevealMapSelection();
            }
        }
        UpdateChartSelection();
    }

    private void TreemapBandChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        FillTreemapBand((TreemapPanel)sender);

    private void TreemapBandLoaded(object sender, RoutedEventArgs e)
    {
        var panel = (TreemapPanel)sender;
        if (panel.Children.Count == 0)
            FillTreemapBand(panel);
    }

    private void FillTreemapBand(TreemapPanel panel)
    {
        panel.Children.Clear();
        panel.Tiles = [];
        if (mapIndex is not { } index || panel.DataContext is not int band || band < 0 || band >= index.BandCount)
            return;

        panel.Tiles = index.ReadBand(band);
        foreach (var tile in panel.Tiles)
            panel.Children.Add(CreateTile(tile));
    }

    private void RevealMapSelection()
    {
        if (ChartMode.SelectedIndex != 0 || selectedNode is not int selected || mapIndex is not { } index)
            return;
        int band = index.FindBand(selected);
        if (band < 0 || band >= Map.Items.Count)
            return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (mapIndex != index || selectedNode != selected || ChartMode.SelectedIndex != 0 || band >= Map.Items.Count)
                return;
            Map.ScrollIntoView(Map.Items[band]);
            Map.UpdateLayout();
            if (Map.ItemContainerGenerator.ContainerFromIndex(band) is ListBoxItem container)
                BringTreemapTileIntoView(container, selected);
        }, DispatcherPriority.Loaded);
    }

    private static void BringTreemapTileIntoView(DependencyObject visual, int selected)
    {
        if (visual is TreemapPanel panel)
        {
            foreach (Button button in panel.Children)
            {
                if (button.Tag is int id && id == selected)
                {
                    button.BringIntoView();
                    break;
                }
            }
            return;
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            BringTreemapTileIntoView(VisualTreeHelper.GetChild(visual, i), selected);
    }

    private Button CreateTile(UsageTile tile, double? barRatio = null)
    {
        var scan = result!;
        long denominator = UsageMap.Bytes(scan[mapFolder], LogicalSize.IsChecked == true);
        string percent = (denominator > 0 ? (double)tile.Bytes / denominator : 0).ToString("P2");
        string size = Display.Bytes(tile.Bytes);
        string path = scan.PathOf(tile.Id);
        string kind = UsagePalette.Label(tile.Kind);
        var tooltip = new StackPanel { MaxWidth = 580 };
        tooltip.Children.Add(new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap });
        tooltip.Children.Add(new TextBlock { Text = $"{kind}  ·  {size}  ·  {percent} of this folder", Margin = new(0, 4, 0, 0) });
        var label = new TextBlock
        {
            Text = tile.Label, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var button = new Button
        {
            Style = (Style)FindResource("TileButton"),
            Background = UsagePalette.Fill(tile.Kind),
            Foreground = tile.Kind == TileKind.Folder ? UsagePalette.Selection : UsagePalette.TileInk,
            ToolTip = tooltip, ClipToBounds = true,
            Tag = tile.Id, BorderBrush = tile.Id == selectedNode ? UsagePalette.Selection : Brushes.Transparent
        };
        AutomationProperties.SetName(button, $"{tile.Label}, {kind}, {size}, {percent} of this folder");
        ToolTipService.SetShowDuration(button, 15000);
        if (barRatio is double ratio)
        {
            button.Background = (Brush)FindResource("SurfaceBrush");
            button.Foreground = (Brush)FindResource("TextBrush");
            button.Padding = new(6, 1, 6, 1);
            button.Margin = new(0, 0, 3, 2);
            button.Height = 26;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            var row = new Grid();
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = new(2, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = new(104) });
            row.Children.Add(label);
            var track = new Grid { Margin = new(10, 0, 8, 0), Height = 10, Background = (Brush)FindResource("ControlBrush") };
            track.ColumnDefinitions.Add(new() { Width = new(ratio, GridUnitType.Star) });
            track.ColumnDefinitions.Add(new() { Width = new(1 - ratio, GridUnitType.Star) });
            track.Children.Add(new Border { Background = UsagePalette.Fill(tile.Kind), CornerRadius = new(2) });
            Grid.SetColumn(track, 1);
            row.Children.Add(track);
            var metric = new TextBlock { Text = size, HorizontalAlignment = HorizontalAlignment.Right };
            Grid.SetColumn(metric, 2);
            row.Children.Add(metric);
            button.Content = row;
        }
        else
        {
            var details = new TextBlock { Text = size, FontWeight = FontWeights.Normal, Opacity = 0.92,
                TextTrimming = TextTrimming.CharacterEllipsis };
            var caption = new Grid { ClipToBounds = true, Visibility = Visibility.Hidden };
            caption.RowDefinitions.Add(new() { Height = GridLength.Auto });
            caption.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(details, 1);
            caption.Children.Add(label);
            caption.Children.Add(details);
            button.Content = caption;
            button.SizeChanged += (_, e) =>
            {
                caption.Visibility = e.NewSize.Width >= 56 && e.NewSize.Height >= 27 ? Visibility.Visible : Visibility.Hidden;
                details.Visibility = e.NewSize.Width >= 68 && e.NewSize.Height >= 42 ? Visibility.Visible : Visibility.Collapsed;
            };
        }

        if (barRatio != null)
            tileButtons.Add(tile.Id, button);
        button.Click += (_, _) =>
        {
            if (scan[tile.Id].IsFolder)
                NavigateMap(tile.Id);
            else
                SelectMapFile(tile.Id);
        };
        return button;
    }

    private void UpdateChartSelection()
    {
        foreach (var (id, button) in tileButtons)
            button.BorderBrush = id == selectedNode ? UsagePalette.Selection : Brushes.Transparent;
        UpdateVisibleTreemapSelection(Map);
        if (result != null && selectedNode is int selection)
        {
            var node = result[selection];
            string size = Display.Bytes(UsageMap.Bytes(node, LogicalSize.IsChecked == true));
            MapSelection.Text = $"{CompactName(selection)}  ·  {size}";
            MapSelection.ToolTip = result.PathOf(selection);
        }
        else
        {
            MapSelection.Text = "";
            MapSelection.ToolTip = null;
        }
    }

    private void UpdateVisibleTreemapSelection(DependencyObject visual)
    {
        if (visual is TreemapPanel panel)
        {
            foreach (Button button in panel.Children)
                button.BorderBrush = button.Tag is int id && id == selectedNode ? UsagePalette.Selection : Brushes.Transparent;
            return;
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            UpdateVisibleTreemapSelection(VisualTreeHelper.GetChild(visual, i));
    }

    private string CompactName(int id)
    {
        string name = result![id].Name;
        if (id != 0)
            return name;
        string leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(name));
        return leaf.Length == 0 || leaf == Path.GetPathRoot(name) ? name : leaf;
    }

    private void TreeSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (revealingSelection || result == null || e.NewValue is not TreeRow { NodeId: int id })
            return;

        revealCancellation?.Cancel();
        selectedNode = id;
        int parent = result[id].ParentId;
        if (id != mapFolder && parent != mapFolder)
        {
            mapFolder = Math.Max(0, parent);
            RefreshMap();
        }
        else if (ChartMode.SelectedIndex == 1 && id != mapFolder && !tileButtons.ContainsKey(id))
        {
            DrawChart();
        }
        else
        {
            UpdateChartSelection();
            RevealMapSelection();
        }
    }

    private void NavigateMap(int folder)
    {
        mapFolder = folder;
        selectedNode = folder;
        RefreshMap();
        _ = RevealSelectionAsync();
    }

    private void SelectMapFile(int id)
    {
        selectedNode = id;
        UpdateChartSelection();
        _ = RevealSelectionAsync();
    }

    private async Task RevealSelectionAsync()
    {
        revealCancellation?.Cancel();
        if (result == null || selectedNode is not int target || Tree.ItemsSource is not TreeRow[] { Length: 1 } roots)
            return;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(treeCancellation.Token);
        revealCancellation = cancellation;
        var path = new Stack<int>();
        for (int id = target; id > 0; id = result[id].ParentId)
            path.Push(id);
        try
        {
            var row = roots[0];
            ItemsControl owner = Tree;
            int index = 0;
            while (true)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                owner.UpdateLayout();
                if (owner.ItemContainerGenerator.ContainerFromIndex(index) == null)
                {
                    FindItemsPanel(owner, owner)?.Reveal(index);
                    owner.UpdateLayout();
                }
                if (owner.ItemContainerGenerator.ContainerFromIndex(index) is not TreeViewItem container)
                    return;
                if (!path.TryPop(out int child))
                {
                    revealingSelection = true;
                    try
                    {
                        container.SetCurrentValue(TreeViewItem.IsSelectedProperty, true);
                        container.BringIntoView();
                    }
                    finally
                    {
                        revealingSelection = false;
                    }
                    return;
                }

                container.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
                var next = await row.RevealChildAsync(child, cancellation.Token);
                if (next == null)
                    return;
                index = row.Children.IndexOf(next);
                row = next;
                owner = container;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (revealCancellation == cancellation)
                revealCancellation = null;
        }
    }

    private static UsageTreePanel? FindItemsPanel(DependencyObject visual, ItemsControl owner)
    {
        if (visual is UsageTreePanel panel && ItemsControl.GetItemsOwner(panel) == owner)
            return panel;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
        {
            var child = VisualTreeHelper.GetChild(visual, i);
            if (child is not TreeViewItem && FindItemsPanel(child, owner) is { } found)
                return found;
        }
        return null;
    }
}
