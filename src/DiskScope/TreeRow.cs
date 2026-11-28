using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using DiskScope.Scanner;

namespace DiskScope;

public sealed class TreeRow
{
    private const int PageSize = 400;
    private readonly ScanResult? result;
    private readonly int id;
    private readonly int depth;
    private readonly bool logical;
    private readonly long driveBytes;
    private readonly string sort;
    private readonly bool descending;
    private Task? load;
    private readonly HashSet<int> revealed = [];
    private int[]? ordered;
    private int next;

    public TreeRow(ScanResult result, int id, int depth, bool logical, long driveBytes, string sort, bool descending)
    {
        (this.result, this.id, this.depth, this.logical, this.driveBytes, this.sort, this.descending) =
            (result, id, depth, logical, driveBytes, sort, descending);
        if (result.Children(id).Any())
            Children.Add(new(depth + 1, "Loading…"));
    }

    private TreeRow(int depth, string label, Action? more = null) =>
        (this.depth, Name, More, sort) = (depth, label, more, "");

    public ObservableCollection<TreeRow> Children { get; } = [];
    public int? NodeId => result == null ? null : id;
    public bool Expanded { get; set; }
    public Action? More { get; }
    public Thickness ToggleIndent => new(Math.Min(depth, 20) * 14 + 4, 0, 0, 0);
    public Thickness NameIndent => new(ToggleIndent.Left + 20, 0, 4, 0);
    private string? Name { get; }
    public string Label => result == null ? Name! : (result[id].IsFolder ? "▰  " : "·  ") + result[id].Name;
    public string? Tooltip => result?.PathOf(id);
    public string? Size => result == null ? null : Display.Bytes(Bytes(result[id]));
    public string? ParentShare => result == null || id == 0 ? null : Percent(Bytes(result[id]), Bytes(result[result[id].ParentId]));
    public string? DriveShare => result == null ? null : Percent(Bytes(result[id]), driveBytes);
    public string? Count => result == null ? null : result[id].FileCount.ToString("N0");
    public string? Modified => result == null || result[id].ModifiedFileTime <= 0
        ? null : DateTime.FromFileTime(result[id].ModifiedFileTime).ToString("yyyy-MM-dd HH:mm");

    private long Bytes(ScanNode node) => logical ? node.LogicalBytes : node.AllocatedBytes;
    private static string Percent(long value, long total) => total <= 0 ? "—" : ((double)value / total).ToString("P2");

    public Task LoadAsync(CancellationToken cancellation) =>
        load ??= LoadCoreAsync(cancellation);

    public async Task<TreeRow?> RevealChildAsync(int child, CancellationToken cancellation)
    {
        await LoadAsync(cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (ordered == null)
            return null;
        var row = Children.FirstOrDefault(item => item.NodeId == child);
        if (row != null)
            return row;
        revealed.Add(child);
        return InsertRow(child);
    }

    private async Task LoadCoreAsync(CancellationToken cancellation)
    {
        if (result == null || Children.Count == 0)
            return;
        try
        {
            var children = await Task.Run(() =>
            {
                var ids = result.Children(id).ToArray();
                cancellation.ThrowIfCancellationRequested();
                Array.Sort(ids, Compare);
                return ids;
            }, cancellation);
            cancellation.ThrowIfCancellationRequested();
            ordered = children;
            Children.Clear();
            AddPage();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private int Compare(int left, int right)
    {
        var a = result![left];
        var b = result[right];
        int order = sort switch
        {
            "Name" => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name),
            "Count" => a.FileCount.CompareTo(b.FileCount),
            "Modified" => a.ModifiedFileTime.CompareTo(b.ModifiedFileTime),
            "Drive" when driveBytes == 0 => 0,
            _ => Bytes(a).CompareTo(Bytes(b))
        };

        if (order != 0)
            return descending ? -order : order;

        order = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        return order == 0 ? left.CompareTo(right) : order;
    }

    private void AddPage()
    {
        if (Children.Count > 0 && Children[^1].More != null)
            Children.RemoveAt(Children.Count - 1);
        int end = Math.Min(next + PageSize, ordered!.Length);
        while (next < end)
        {
            int child = ordered[next++];
            if (!revealed.Remove(child))
                InsertRow(child);
        }
        if (next < ordered.Length)
            Children.Add(new(depth + 1, $"Load more ({ordered.Length - next:N0} remaining)", AddPage));
    }

    private TreeRow InsertRow(int child)
    {
        var row = new TreeRow(result!, child, depth + 1, logical, driveBytes, sort, descending);
        int index = Children.Count;
        while (index > 0 && (Children[index - 1].NodeId is not int previous || Compare(previous, child) > 0))
            index--;
        Children.Insert(index, row);
        return row;
    }
}

public sealed class UsageTreePanel : VirtualizingStackPanel
{
    internal void Reveal(int index) => BringIndexIntoView(index);
}

internal static class Display
{
    private static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];

    public static string Bytes(long value)
    {
        double amount = value;
        int unit = 0;
        while (amount >= 1024 && unit < Units.Length - 1)
        {
            amount /= 1024;
            unit++;
        }
        return $"{amount.ToString(unit == 0 ? "N0" : "N1")} {Units[unit]}";
    }
}
