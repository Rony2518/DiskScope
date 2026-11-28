using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DiskScope.Scanner;

namespace DiskScope;

internal enum TileKind { Folder, Video, Audio, Image, Archive, Software, Document, Other }

internal readonly record struct UsageTile(int Id, string Label, long Bytes, TileKind Kind);

internal sealed class UsageMapIndex
{
    public const int ItemsPerBand = 12;
    private readonly ScanResult scan;
    private readonly bool logical;
    private readonly int[] ids;

    public UsageMapIndex(ScanResult scan, int folder, bool logical, CancellationToken cancellation)
    {
        this.scan = scan;
        this.logical = logical;
        var children = new List<int>();
        foreach (int id in scan.Children(folder))
        {
            if ((children.Count & 4095) == 0)
                cancellation.ThrowIfCancellationRequested();
            children.Add(id);
        }
        ids = children.ToArray();
        Array.Sort(ids, Compare);
        cancellation.ThrowIfCancellationRequested();
    }

    public int Count => ids.Length;
    public int BandCount => (int)((Count + (long)ItemsPerBand - 1) / ItemsPerBand);

    public UsageTile[] ReadBand(int band) =>
        ids.Skip(band * ItemsPerBand).Take(ItemsPerBand).Select(Tile).ToArray();

    public UsageTile[] ReadTop() => ids.Take(10).Select(Tile).ToArray();

    public int FindBand(int id)
    {
        int rank = Array.BinarySearch(ids, id, Comparer<int>.Create(Compare));
        return rank < 0 ? -1 : rank / ItemsPerBand;
    }

    public UsageTile Tile(int id) => UsageMap.Create(scan, id, logical);

    private int Compare(int left, int right)
    {
        int order = UsageMap.Bytes(scan[right], logical).CompareTo(UsageMap.Bytes(scan[left], logical));
        return order == 0 ? left.CompareTo(right) : order;
    }
}

internal static class UsageMap
{
    public static long Bytes(ScanNode node, bool logical) => logical ? node.LogicalBytes : node.AllocatedBytes;

    public static UsageTile Create(ScanResult scan, int id, bool logical)
    {
        var node = scan[id];
        return new(id, node.Name, Bytes(node, logical), node.IsFolder ? TileKind.Folder : Classify(node.Name));
    }
    private static TileKind Classify(string name) => ClassifyExtension(Path.GetExtension(name).ToLowerInvariant());

    internal static TileKind ClassifyExtension(string extension) => extension switch
    {
        ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" or ".wmv" or ".m4v" or ".mpeg" => TileKind.Video,
        ".mp3" or ".wav" or ".flac" or ".m4a" or ".aac" or ".ogg" or ".opus" => TileKind.Audio,
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".svg" or ".heic" or ".ico" or ".bmp" or ".tiff" or ".raw" => TileKind.Image,
        ".zip" or ".7z" or ".rar" or ".gz" or ".tar" or ".xz" or ".zst" or ".cab" or ".iso" => TileKind.Archive,
        ".exe" or ".msi" or ".dll" or ".sys" or ".msix" or ".appx" or ".bin" or ".jar" or ".pyd" => TileKind.Software,
        ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".md" or ".csv" or ".rtf" => TileKind.Document,
        _ => TileKind.Other
    };
}

public sealed class TreemapPanel : Panel
{
    internal IReadOnlyList<UsageTile> Tiles { get; set; } = [];

    protected override Size MeasureOverride(Size availableSize)
    {
        var bounds = new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);
        var boxes = Layout(Tiles, bounds);
        for (int i = 0; i < boxes.Length; i++)
            InternalChildren[i].Measure(Inset(boxes[i]).Size);
        return bounds;
    }

    protected override Size ArrangeOverride(Size bounds)
    {
        var boxes = Layout(Tiles, bounds);
        for (int i = 0; i < boxes.Length; i++)
        {
            var box = Inset(boxes[i]);
            InternalChildren[i].Measure(box.Size);
            InternalChildren[i].Arrange(box);
        }
        return bounds;
    }

    private static Rect Inset(Rect box)
    {
        double gap = Math.Min(1.5, Math.Min(box.Width, box.Height) * 0.1);
        box.Inflate(-gap, -gap);
        return box;
    }

    internal static Rect[] Layout(IReadOnlyList<UsageTile> tiles, Size bounds)
    {
        if (tiles.Count == 0 || bounds.Width == 0 || bounds.Height == 0)
            return new Rect[tiles.Count];

        long largest = tiles.Max(tile => tile.Bytes);
        Rect[] boxes = [];
        // Increase the minimum area only when the proportional layout produces unreadably small targets.
        foreach (double fraction in new double[] { 0, 1.0 / 64, 1.0 / 16, 1.0 / 4, 1 })
        {
            double minimum = Math.Max(1, largest * fraction);
            var weights = tiles.Select(tile => Math.Max(minimum, tile.Bytes)).ToArray();
            double scale = bounds.Width * bounds.Height / weights.Sum();
            for (int index = 0; index < weights.Length; index++)
                weights[index] *= scale;
            boxes = Squarify(weights, bounds);
            if (boxes.All(box => box.Width >= 68 && box.Height >= 42))
                break;
        }
        return boxes;
    }

    private static Rect[] Squarify(double[] sizes, Size bounds)
    {
        var boxes = new Rect[sizes.Length];        var open = new Rect(bounds);
        for (int start = 0; start < sizes.Length;)
        {
            double side = Math.Min(open.Width, open.Height);
            if (side <= 0)
                break;

            int end = start + 1;
            double sum = sizes[start], min = sum, max = sum;
            double cost = Worst(sum, min, max, side);
            while (end < sizes.Length)
            {
                double candidate = sizes[end];
                double next = Worst(sum + candidate, Math.Min(min, candidate), Math.Max(max, candidate), side);
                if (next > cost)
                    break;
                sum += candidate;
                min = Math.Min(min, candidate);
                max = Math.Max(max, candidate);
                cost = next;
                end++;
            }

            bool column = open.Width >= open.Height;
            double thickness = end == sizes.Length
                ? (column ? open.Width : open.Height)
                : Math.Min(sum / side, column ? open.Width : open.Height);
            double offset = 0;
            for (int i = start; i < end; i++)
            {
                double length = i == end - 1 ? Math.Max(0, side - offset) : sizes[i] / sum * side;
                boxes[i] = column ? new Rect(open.X, open.Y + offset, thickness, length)
                    : new Rect(open.X + offset, open.Y, length, thickness);
                offset += length;
            }

            open = column
                ? new(open.X + thickness, open.Y, Math.Max(0, open.Width - thickness), open.Height)
                : new(open.X, open.Y + thickness, open.Width, Math.Max(0, open.Height - thickness));
            start = end;
        }
        return boxes;
    }

    private static double Worst(double sum, double min, double max, double side)
    {
        double ratio = sum / side;
        return Math.Max(max / (ratio * ratio), ratio * ratio / min);
    }
}

internal static class UsagePalette
{
    private static readonly (string Label, Brush Fill)[] Colors =
    [
        ("Folders", Color("#526785")), ("Video", Color("#B676DA")),
        ("Audio", Color("#DF85A5")), ("Images", Color("#58CCC0")),
        ("Archives", Color("#EDB76F")), ("Software", Color("#719FF2")),
        ("Documents", Color("#B0CE73")), ("Other", Color("#8893A7"))
    ];

    public static string Label(TileKind kind) => Colors[(int)kind].Label;
    public static Brush Fill(TileKind kind) => Colors[(int)kind].Fill;
    public static readonly Brush Selection = Color("#F7F8FF");
    public static readonly Brush TileInk = Color("#101521");

    private static Brush Color(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
