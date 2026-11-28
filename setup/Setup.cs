using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("DiskScope Setup")]
[assembly: AssemblyProduct("DiskScope")]
[assembly: AssemblyVersion("1.0.5.0")]
[assembly: AssemblyFileVersion("1.0.5.0")]

internal static class Setup
{
#if FRAMEWORK_DEPENDENT
    private const string DesktopRuntimePage = "https://dotnet.microsoft.com/download/dotnet/10.0";
#else
    private const string DesktopRuntimePage = null;
#endif
    private const string Version = "1.0.5";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DiskScope";
    private const string AppName = "DiskScope.exe";
    private const string RemoverName = "Uninstall DiskScope.exe";
    private const string TemporaryPrefix = "DiskScope-Uninstall-";
    private static readonly string InstallDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "DiskScope");
    private static readonly string App = Path.Combine(InstallDirectory, AppName);
    private static readonly string Remover = Path.Combine(InstallDirectory, RemoverName);
    private static readonly string LicensePath = Path.Combine(InstallDirectory, "LICENSE.txt");
    private static readonly string NoticesPath = Path.Combine(InstallDirectory, "THIRD-PARTY-NOTICES.txt");
    private static readonly string StartMenu = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), "DiskScope.lnk");

    [STAThread]
    private static int Main(string[] args)
    {
        bool verify = args.Length == 1 && args[0] == "--verify";
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
#if UNINSTALLER
            if (args.Length == 2 && args[0] == "--finish-uninstall")
            {
                string temporary = Assembly.GetExecutingAssembly().Location;
                string name = ValidateUninstallCopy(temporary);
                try { return RunWindow(true, () => FinishUninstall(int.Parse(args[1])), null, true); }
                finally { ScheduleUninstallCleanup(temporary, name); }
            }
            using (var confirmation = new SetupWindow(true, Version, InstallDirectory, null, null, false))
            {
                Application.Run(confirmation);
                if (!confirmation.Confirmed)
                    return 0;
            }
            StartUninstallCopy();
#else
            if (verify)
            {
                VerifyPayload();
                return 0;
            }
            return RunWindow(false, Install, () =>
            {
                using (Process.Start(new ProcessStartInfo(App) { UseShellExecute = true })) { }
            }, false);
#endif
#if UNINSTALLER
            return 0;
#endif
        }
        catch (Exception exception)
        {
            if (!verify)
                MessageBox.Show(exception.Message, "DiskScope Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static int RunWindow(bool uninstall, Action operation, Action launch, bool startImmediately)
    {
        using (var window = new SetupWindow(uninstall, Version, InstallDirectory, operation, launch, startImmediately,
            !uninstall && File.Exists(App), DesktopRuntimePage))
        {
            Application.Run(window);
            return window.ExitCode;
        }
    }

    private static void CheckApplicationClosed()
    {
        // Windows blocks replacement of an open executable. Identify just this installed path.
        foreach (var process in Process.GetProcessesByName("DiskScope"))
        {
            using (process)
            {
                string path = null;
                try { path = process.MainModule.FileName; }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
                if (string.Equals(App, path, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Close the installed copy of DiskScope before continuing.");
            }
        }
    }

    private static void CheckLocalPath(string path)
    {
        // Do not traverse junctions or links when updating or removing installed files.
        for (string current = path; current != null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Setup cannot use a path that contains a link: " + current);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

#if UNINSTALLER
    private static void StartUninstallCopy()
    {
        string temporary = Path.Combine(Path.GetTempPath(), TemporaryPrefix + Guid.NewGuid().ToString("N") + ".exe");
        File.Copy(Assembly.GetExecutingAssembly().Location, temporary);
        try
        {
            using (var current = Process.GetCurrentProcess())
            using (Process.Start(new ProcessStartInfo(temporary, "--finish-uninstall " + current.Id)
                { UseShellExecute = false })) { }
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    private static string ValidateUninstallCopy(string temporary)
    {
        string name = Path.GetFileNameWithoutExtension(temporary);
        Guid random;
        if (!name.StartsWith(TemporaryPrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name.Substring(TemporaryPrefix.Length), "N", out random) ||
            !string.Equals(Path.GetDirectoryName(temporary), Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
            throw new IOException("Start uninstall from Windows Installed apps.");
        return name;
    }

    private static void FinishUninstall(int originalPid)
    {
        try
        {
            using (var original = Process.GetProcessById(originalPid))
                if (!original.WaitForExit(5000))
                    throw new IOException("Close the previous DiskScope uninstaller and try again.");
        }
        catch (ArgumentException) { } // The launching process already exited.

        CheckApplicationClosed();
        CheckLocalPath(App);
        CheckLocalPath(Remover);
        CheckLocalPath(StartMenu);
        CheckLocalPath(LicensePath);
        CheckLocalPath(NoticesPath);
        File.Delete(App);
        File.Delete(Remover);
        File.Delete(StartMenu);
        File.Delete(LicensePath);
        File.Delete(NoticesPath);
        if (Directory.Exists(InstallDirectory) && Directory.GetFileSystemEntries(InstallDirectory).Length == 0)
            Directory.Delete(InstallDirectory);
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
    }

    private static void ScheduleUninstallCleanup(string temporary, string name)
    {
        // The process image is locked until exit. The command receives only the validated GUID filename.
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string arguments = "/d /q /c \"\"" + Path.Combine(windows, "ping.exe") +
            "\" -n 3 127.0.0.1 >nul & del /q " + name + ".exe\"";
        using (Process.Start(new ProcessStartInfo(Path.Combine(windows, "cmd.exe"), arguments)
            { WorkingDirectory = Path.GetDirectoryName(temporary), UseShellExecute = false, CreateNoWindow = true })) { }
    }
#else
    private static void Install()
    {
#if FRAMEWORK_DEPENDENT
        CheckDesktopRuntime();
#endif
        CheckApplicationClosed();
        CheckLocalPath(App);
        CheckLocalPath(Remover);
        CheckLocalPath(StartMenu);
        CheckLocalPath(LicensePath);
        CheckLocalPath(NoticesPath);
        Directory.CreateDirectory(InstallDirectory);
        WriteStaged(App, stream =>
        {
            using (var compressed = Resource("DiskScope.Payload"))
            using (var payload = new GZipStream(compressed, CompressionMode.Decompress))
                payload.CopyTo(stream);
        });
        WriteStaged(Remover, stream =>
        {
            using (var remover = Resource("DiskScope.Remover"))
                remover.CopyTo(stream);
        });
        InstallResource("DiskScope.License", LicensePath);
        InstallResource("DiskScope.Notices", NoticesPath);
        CreateShortcut();
        using (var key = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            key.SetValue("DisplayName", "DiskScope");
            key.SetValue("DisplayVersion", Version);
            key.SetValue("Publisher", "DiskScope");
            key.SetValue("DisplayIcon", "\"" + App + "\",0");
            key.SetValue("InstallLocation", InstallDirectory);
            key.SetValue("UninstallString", "\"" + Remover + "\"");
            key.SetValue("EstimatedSize", (int)(new FileInfo(App).Length / 1024), RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
    }

#if FRAMEWORK_DEPENDENT
    private static void CheckDesktopRuntime()
    {
        string root = Environment.GetEnvironmentVariable("DOTNET_ROOT_X64");
        if (string.IsNullOrEmpty(root))
            root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (string.IsNullOrEmpty(root))
        {
            using (var location = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64"))
                root = location == null ? null : location.GetValue("InstallLocation") as string;
            if (string.IsNullOrEmpty(root))
                root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
        }
        if (!File.Exists(Path.Combine(root, "dotnet.exe")) ||
            !HasFramework(root, "Microsoft.WindowsDesktop.App", "PresentationFramework.dll") ||
            !HasFramework(root, "Microsoft.NETCore.App", "hostpolicy.dll"))
            throw new IOException("Install the Microsoft .NET 10 Desktop Runtime (x64) using the link below, then retry. The offline DiskScope installer also includes it.");
    }

    private static bool HasFramework(string root, string framework, string library)
    {
        string folder = Path.Combine(root, "shared", framework);
        if (!Directory.Exists(folder))
            return false;
        foreach (string directory in Directory.EnumerateDirectories(folder))
        {
            System.Version version;
            if (System.Version.TryParse(Path.GetFileName(directory), out version) && version.Major == 10 &&
                File.Exists(Path.Combine(directory, library)))
                return true;
        }
        return false;
    }
#endif

    private static void InstallResource(string name, string destination)
    {
        WriteStaged(destination, stream =>
        {
            using (var source = Resource(name))
                source.CopyTo(stream);
        });
    }

    private static void CreateShortcut()
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        object shortcut = null;
        try
        {
            shortcut = shell.CreateShortcut(StartMenu);
            dynamic link = shortcut;
            link.TargetPath = App;
            link.IconLocation = App + ",0";
            link.WorkingDirectory = InstallDirectory;
            link.Description = "Explore disk usage";
            link.Save();
        }
        finally
        {
            if (shortcut != null)
                Marshal.ReleaseComObject(shortcut);
            Marshal.ReleaseComObject(shell);
        }
    }

    private static void WriteStaged(string destination, Action<Stream> write)
    {
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                write(stream);
            if (File.Exists(destination))
                File.Replace(temporary, destination, null);
            else
                File.Move(temporary, destination);
        }
        finally { File.Delete(temporary); }
    }

    private static Stream Resource(string name)
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (stream == null)
            throw new InvalidDataException("The setup payload is incomplete.");
        return stream;
    }

    private static void VerifyPayload()
    {
        string expected;
        using (var text = new StreamReader(Resource("DiskScope.PayloadHash")))
            expected = text.ReadToEnd().Trim();
        using (var compressed = Resource("DiskScope.Payload"))
        using (var payload = new GZipStream(compressed, CompressionMode.Decompress))
        using (var sha = SHA256.Create())
        {
            string actual = BitConverter.ToString(sha.ComputeHash(payload)).Replace("-", "");
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The embedded DiskScope executable failed verification.");
        }
        using (var remover = Resource("DiskScope.Remover"))
            if (remover.ReadByte() != 'M' || remover.ReadByte() != 'Z')
                throw new InvalidDataException("The uninstall executable is invalid.");
        using (var license = Resource("DiskScope.License"))
        using (var notices = Resource("DiskScope.Notices"))
            if (license.Length == 0 || notices.Length == 0)
                throw new InvalidDataException("Setup is missing license information.");
    }
#endif
}
