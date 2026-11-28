using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DiskScope;

public partial class App : Application
{
    private const string InstanceId = "DiskScope.96043808-10e3-4986-ae52-890bbad78cbc";
    private Mutex? instance;
    private readonly uint activateMessage = RegisterWindowMessage(InstanceId);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!AcquireInstance(e.Args.Contains("--restart-elevated", StringComparer.Ordinal)))
        {
            ActivateExisting();
            Shutdown();
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.SourceInitialized += (_, _) =>
        {
            var source = (HwndSource)PresentationSource.FromVisual(window);
            source.AddHook(HandleMessage);
            ChangeWindowMessageFilterEx(source.Handle, activateMessage, 1, 0);
            SetProp(source.Handle, InstanceId, 1);
        };
        window.Show();
    }

    private bool AcquireInstance(bool waitForExit)
    {
        long deadline = Environment.TickCount64 + (waitForExit ? 15000 : 0);
        do
        {
            try
            {
                var guard = new Mutex(false, @"Local\" + InstanceId, out bool first);
                if (first)
                {
                    instance = guard;
                    return true;
                }
                guard.Dispose();
            }
            catch (UnauthorizedAccessException)
            {
                // A differently elevated copy can own the guard.
            }
            if (!waitForExit || Environment.TickCount64 >= deadline)
                return false;
            Thread.Sleep(75);
        } while (true);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }

    private void ActivateExisting()
    {
        if (activateMessage == 0)
            return;

        for (int attempt = 0; attempt < 30; attempt++)
        {
            nint target = 0;
            EnumWindows((handle, _) =>
            {
                if (GetProp(handle, InstanceId) == 0)
                    return true;
                target = handle;
                return false;
            }, 0);
            if (target != 0)
            {
                GetWindowThreadProcessId(target, out uint processId);
                AllowSetForegroundWindow(processId);
                PostMessage(target, activateMessage, 0, 0);
                return;
            }

            Thread.Sleep(50);
        }
    }

    private nint HandleMessage(nint handle, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (activateMessage != 0 && message == activateMessage)
        {
            if (MainWindow.WindowState == WindowState.Minimized)
                ShowWindow(handle, 9);
            MainWindow.Activate();
            handled = true;
        }
        return 0;
    }

    private delegate bool WindowCallback(nint handle, nint parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll")]
    private static extern bool ChangeWindowMessageFilterEx(nint handle, uint message, uint action, nint details);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetProp(nint handle, string name, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetProp(nint handle, string name);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowCallback callback, nint parameter);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint handle, int command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(nint handle, uint message, nint wParam, nint lParam);
}
