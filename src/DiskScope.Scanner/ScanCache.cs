using System.Text;

namespace DiskScope.Scanner;

public sealed record CachedScan(ScanResult Result, long VolumeSize, DateTime SavedAtUtc);

public static class ScanCache
{
    private const int Format = 0x31534344; // DCS1

    public static void Save(string path, ScanResult result, long volumeSize, CancellationToken cancellation = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(Format);
                writer.Write(DateTime.UtcNow.ToBinary());
                writer.Write(volumeSize);
                writer.Write(result.RootPath);
                writer.Write(result.Count);
                for (int id = 0; id < result.Count; id++)
                {
                    if ((id & 4095) == 0)
                        cancellation.ThrowIfCancellationRequested();
                    var node = result[id];
                    writer.Write(node.ParentId);
                    writer.Write(node.IsFolder);
                    writer.Write(node.ModifiedFileTime);
                    if (!node.IsFolder)
                    {
                        writer.Write(node.LogicalBytes);
                        writer.Write(node.AllocatedBytes);
                    }
                    if (id != 0)
                        writer.Write(node.Name);
                }

                writer.Write(result.Skipped.Count);
                foreach (var entry in result.Skipped)
                {
                    cancellation.ThrowIfCancellationRequested();
                    writer.Write(entry.Path);
                    writer.Write(entry.Reason);
                }
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static CachedScan Load(string path, CancellationToken cancellation = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        if (reader.ReadInt32() != Format)
            throw new InvalidDataException("This scan cache uses an unsupported format.");

        DateTime saved = DateTime.FromBinary(reader.ReadInt64());
        long volume = reader.ReadInt64();
        string root = reader.ReadString();
        int count = reader.ReadInt32();
        if (!Path.IsPathFullyQualified(root) || count < 1 || count > (stream.Length - stream.Position) / 13 || volume < 0)
            throw new InvalidDataException("The scan cache header is invalid.");

        var nodes = new List<ScanNode>(count);
        for (int id = 0; id < count; id++)
        {
            if ((id & 4095) == 0)
                cancellation.ThrowIfCancellationRequested();
            int parent = reader.ReadInt32();
            bool folder = reader.ReadBoolean();
            long modified = reader.ReadInt64();
            long logical = folder ? 0 : reader.ReadInt64();
            long allocated = folder ? 0 : reader.ReadInt64();
            string name = id == 0 ? root : reader.ReadString();
            if ((id == 0 ? parent != -1 || !folder : parent < 0 || parent >= id || !nodes[parent].IsFolder) ||
                logical < 0 || allocated < 0 || modified < 0 || modified > DateTime.MaxValue.ToFileTimeUtc() ||
                (id > 0 && (name.Length == 0 || name is "." or ".." || name.IndexOfAny(['\\', '/', ':', '\0']) >= 0)))
                throw new InvalidDataException("The scan cache contains an invalid item.");
            ScanResult.AddNode(nodes, new() { IsFolder = folder, ModifiedFileTime = modified,
                LogicalBytes = logical, AllocatedBytes = allocated }, parent, name);
        }
        ScanResult.RollUp(nodes, cancellation);

        int omitted = reader.ReadInt32();
        if (omitted < 0 || omitted > (stream.Length - stream.Position) / 2)
            throw new InvalidDataException("The scan cache contains an invalid skipped count.");
        var skipped = new SkippedItem[omitted];
        for (int index = 0; index < omitted; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            skipped[index] = new(reader.ReadString(), reader.ReadString());
        }
        return new(new(root, nodes, skipped), volume, saved);
    }
}
