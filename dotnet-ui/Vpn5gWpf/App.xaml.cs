using System;
using System.Diagnostics;
using System.IO;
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

        // Crash diagnostics: a WPF crash (in CI or on a user PC) leaves no
        // trace in the console. Log it to a file so the next failure names
        // the exception instead of guessing.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogCrash(args.ExceptionObject as Exception, "AppDomain.UnhandledException");
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception, "DispatcherUnhandledException");
            // Never let one UI-thread exception kill the whole app: log it
            // and keep running. (1.1.46: PollOnceAsync used to crash the
            // app on every launch; the poll itself is fixed too, this is
            // the safety net so no future transient UI error can do it.)
            args.Handled = true;
        };
        LogStartup();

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

    private static void LogStartup()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TAHA VPN 5G");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "wpf-crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Started: ProcessPath={Environment.ProcessPath} BaseDirectory={AppContext.BaseDirectory}\n");
        }
        catch { }
    }

    private static void LogCrash(Exception? ex, string source)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TAHA VPN 5G");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "wpf-crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}: {ex?.GetType().FullName}: {ex?.Message}\n{ex}\n");
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mutex?.ReleaseMutex();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
