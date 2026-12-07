using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace Vpn5gWpf;

/// <summary>
/// Application entry point.
/// Single instance: a second launch brings the running window forward and
/// exits (same semantics as the old C++ launcher). The engine (vpn5g.exe)
/// has its own single-instance guard; this one guards the WPF window.
/// </summary>
public partial class App : System.Windows.Application
{
    private const string MutexName = "TAHA VPN 5G WPF Single Instance";
    private static Mutex? _mutex;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_RESTORE = 9;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Persian-first formatting (prices, GB, dates) on every thread.
        var fa = new CultureInfo("fa-IR");
        CultureInfo.CurrentCulture = fa;
        CultureInfo.DefaultThreadCurrentCulture = fa;
        CultureInfo.DefaultThreadCurrentUICulture = fa;

        bool createdNew;
        _mutex = new Mutex(initiallyOwned: true, name: MutexName, createdNew: out createdNew);
        if (!createdNew)
        {
            BringExistingToFront();
            Shutdown();
            return;
        }

        var main = new MainWindow();
        MainWindow = main;
        main.Show();
    }

    private static void BringExistingToFront()
    {
        try
        {
            var me = Process.GetCurrentProcess();
            foreach (var p in Process.GetProcessesByName(me.ProcessName))
            {
                if (p.Id == me.Id) continue;
                var hWnd = p.MainWindowHandle;
                if (hWnd == IntPtr.Zero) continue;
                ShowWindow(hWnd, SW_RESTORE);
                SetForegroundWindow(hWnd);
                return;
            }
        }
        catch
        {
            // Best effort only: the other instance is already running and
            // usable; failing to raise it is not fatal.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mutex?.ReleaseMutex();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
