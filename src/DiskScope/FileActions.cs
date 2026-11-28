using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace DiskScope;

internal static class FileActions
{
    private static readonly StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
    private static readonly HashSet<string> ProtectedRootEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Windows.old", "Program Files", "Program Files (x86)", "ProgramData", "Boot", "EFI", "Recovery",
        "System Volume Information", "$Recycle.Bin", "Documents and Settings", "hiberfil.sys", "pagefile.sys",
        "swapfile.sys", "bootmgr", "bootnxt", "NTDETECT.COM", "ntldr", "boot.ini", "Config.Msi", "$WinREAgent"
    };
    private static readonly string[] ProtectedPaths =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        AppContext.BaseDirectory
    ];

    public static bool IsProtected(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            return true;
        string? root = Path.GetPathRoot(path);
        if (root == null || path.Equals(root, IgnoreCase))
            return true;
        var parts = path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || ProtectedRootEntries.Contains(parts[0]))
            return true;
        if (parts[0].Equals("Users", IgnoreCase) && (parts.Length <= 2 ||
            parts.Length == 3 && parts[2].Equals("AppData", IgnoreCase)))
            return true;
        return ProtectedPaths.Any(protectedPath => protectedPath.Length > 0 && (IsUnder(path, protectedPath) || IsUnder(protectedPath, path)));
    }

    private static bool IsUnder(string path, string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(folder);
        return path.Equals(folder, IgnoreCase) ||
            (path.StartsWith(folder, IgnoreCase) && path.Length > folder.Length && path[folder.Length] == '\\');
    }

    public static void ValidateDelete(string path, bool folder, bool recycle, bool walkFolder)
    {
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!path.Equals(normalized, IgnoreCase) || IsProtected(normalized))
            throw new IOException("DiskScope protects this location from deletion.");
        var longPath = new StringBuilder(32768);
        uint characters = GetLongPathName(@"\\?\" + normalized, longPath, (uint)longPath.Capacity);
        if (characters < 5 || characters >= longPath.Capacity || IsProtected(longPath.ToString(4, (int)characters - 4)))
            throw new IOException("DiskScope could not verify that this is an unprotected local path.");
        if (recycle && new DriveInfo(Path.GetPathRoot(normalized)!).DriveType != DriveType.Fixed)
            throw new IOException("Recycle Bin is available for local fixed drives. This item was kept.");

        FileAttributes attributes = File.GetAttributes(normalized);
        if (((attributes & FileAttributes.Directory) != 0) != folder ||
            (attributes & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0)
            throw new IOException("The item changed or is a system file or reparse point.");

        for (string? parent = Path.GetDirectoryName(normalized); parent != null; parent = Path.GetDirectoryName(parent))
        {
            if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A parent of this item is a symbolic link, junction, or mount point.");
        }

        if (folder && walkFolder)
        {
            var pending = new Stack<string>();
            pending.Push(normalized);
            while (pending.TryPop(out string? current))
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(current))
                {
                    var flags = File.GetAttributes(entry);
                    if ((flags & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0)
                        throw new IOException("The folder contains a system file, symbolic link, junction, or mount point.");
                    if ((flags & FileAttributes.Directory) != 0)
                        pending.Push(entry);
                }
            }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetLongPathName(string path, StringBuilder longPath, uint capacity);

    public static void Delete(string path, bool folder, bool recycle, nint window)
    {
        ValidateDelete(path, folder, recycle, walkFolder: folder && !recycle);
        if (!recycle)
        {
            if (folder)
                Directory.Delete(path, recursive: true);
            else
                File.Delete(path);
            return;
        }

        // Keep shell confirmations enabled, including its warning if recycling is unavailable.
        const uint allowUndo = 0x0040, onlySelectedItem = 0x2000, wantNukeWarning = 0x4000, recycleOnDelete = 0x00080000;
        var operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(
            new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), throwOnError: true)!)!;
        object? item = null;
        try
        {
            operation.SetOwnerWindow(window);
            operation.SetOperationFlags(allowUndo | onlySelectedItem | wantNukeWarning | recycleOnDelete);
            Guid iid = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
            SHCreateItemFromParsingName(path, 0, ref iid, out item);
            operation.DeleteItem(item, 0);
            operation.PerformOperations();
            operation.GetAnyOperationsAborted(out bool aborted);
            if (aborted || File.Exists(path) || Directory.Exists(path))
                throw new OperationCanceledException("Windows did not complete the deletion.");
        }
        finally
        {
            if (item != null)
                Marshal.ReleaseComObject(item);
            Marshal.ReleaseComObject(operation);
        }
    }

    public static void ShowProperties(string path, nint window)
    {
        var operation = new ShellExecuteInfo
        {
            Size = (uint)Marshal.SizeOf<ShellExecuteInfo>(), Mask = 0x0000000c, Window = window,
            Verb = "properties", File = path, Show = 1
        };
        if (!ShellExecuteEx(ref operation))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public uint Size, Mask;
        public nint Window;
        public string? Verb, File, Parameters, Directory;
        public int Show;
        public nint Instance, ItemIdList;
        public string? Class;
        public nint ClassKey;
        public uint HotKey;
        public nint Icon, Process;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteEx(ref ShellExecuteInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, nint bindContext, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out object shellItem);

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(nint sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(nint dialog);
        void SetProperties(nint properties);
        void SetOwnerWindow(nint window);
        void ApplyPropertiesToItem(nint item);
        void ApplyPropertiesToItems(nint items);
        void RenameItem(nint item, nint name, nint sink);
        void RenameItems(nint items, nint name);
        void MoveItem(nint item, nint destination, nint name, nint sink);
        void MoveItems(nint items, nint destination);
        void CopyItem(nint item, nint destination, nint name, nint sink);
        void CopyItems(nint items, nint destination);
        void DeleteItem([MarshalAs(UnmanagedType.Interface)] object item, nint sink);
        void DeleteItems(nint items);
        void NewItem(nint directory, uint attributes, nint name, nint template, nint sink);
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
