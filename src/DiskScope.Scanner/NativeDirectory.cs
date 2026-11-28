using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskScope.Scanner;

internal readonly record struct DirectoryEntry(string Name, long Logical, long Allocated,
    long Modified, FileAttributes Attributes);

internal static partial class NativeDirectory
{
    private const int FileIdBothDirectoryInfo = 10;
    private const int FileNameOffset = 104;
    private const int NoMoreFiles = 18;

    public static IEnumerable<List<DirectoryEntry>> Read(string path, byte[] buffer)
    {
        using var handle = CreateFile(ExtendedPath(path), 1, 7, 0, 3, 0x02200000, 0);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        if (!GetAttributeTag(handle, 9, out var tag, 8))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if ((tag.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Reparse point skipped (symbolic link, junction, or mount point).");

        while (ReadBatch(handle, FileIdBothDirectoryInfo, buffer, (uint)buffer.Length))
            yield return Parse(buffer);

        int error = Marshal.GetLastPInvokeError();
        if (error != NoMoreFiles && error != 2)
            throw new Win32Exception(error);
    }

    private static List<DirectoryEntry> Parse(byte[] buffer)
    {
        var entries = new List<DirectoryEntry>();
        int offset = 0;
        while (true)
        {
            var name = System.Text.Encoding.Unicode.GetString(buffer, offset + FileNameOffset,
                BitConverter.ToInt32(buffer, offset + 60));
            if (name is not "." and not "..")
            {
                entries.Add(new(name, BitConverter.ToInt64(buffer, offset + 40),
                    BitConverter.ToInt64(buffer, offset + 48), BitConverter.ToInt64(buffer, offset + 24),
                    (FileAttributes)BitConverter.ToInt32(buffer, offset + 56)));
            }

            int next = BitConverter.ToInt32(buffer, offset);
            if (next == 0)
                return entries;
            offset += next;
        }
    }

    private static string ExtendedPath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path :
        path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag
    {
        public FileAttributes Attributes;
        public uint ReparseTag;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode,
        SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share,
        nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool ReadBatch(SafeFileHandle handle, int info, [Out] byte[] buffer, uint length);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool GetAttributeTag(SafeFileHandle handle, int info, out AttributeTag tag, uint length);
}
