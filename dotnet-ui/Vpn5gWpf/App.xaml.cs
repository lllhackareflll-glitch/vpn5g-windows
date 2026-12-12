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

        // 1.1.53: single-instance with zombie reaping. A previous
        // Vpn5gWpf.exe can be alive but windowless — hidden by BeginQuit
        // and never actually exited (its Dispatcher.Invoke(Close) never
        // ran because the UI thread was frozen). The old code then just
        // exited: the user double-clicked and NOTHING happened, no
        // window, no error — the "app does not come up at all" report.
        // Acquire pattern: create unowned, then WaitOne(0). If the
        // mutex is abandoned (previous owner died holding it), WaitOne
        // throws AbandonedMutexException AND grants ownership — that is
        // not an error, it is the proof the previous instance is dead.
        _mutex = new Mutex(initiallyOwned: false, name: MutexName, createdNew: out var createdNew);
        if (!TryAcquireSingleInstance())
        {
            // Another live instance owns it. 1.1.54: if that instance is
            // an OLDER version (upgrade installed/portable-copied while
            // the old UI was still running), kill it and take over —
            // bringing the old window to front made the new version
            // look identical to the old broken one (no servers, menus
            // hiding, zero diagnostics from the new code). A windowless
            // zombie is reaped the same way. Only a same/newer version
            // with a real window is brought to front.
            if ((KillOlderInstance() || ReapZombieInstance()) && TryAcquireSingleInstance())
            {
                LogLine("Took over the single-instance mutex from an older/zombie Vpn5gWpf.exe.");
            }
            else
            {
                BringExistingToFront();
                Shutdown();
                return;
            }
        }

        var main = new MainWindow();
        MainWindow = main;
        main.Show();
    }

    /// <summary>
    /// Try to take the single-instance mutex right now. True when this
    /// process owns it afterwards (including the abandoned case, where
    /// WaitOne throws AbandonedMutexException but still grants it).
    /// </summary>
    private static bool TryAcquireSingleInstance()
    {
        if (_mutex is null) return false;
        try
        {
            return _mutex.WaitOne(TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    /// <summary>
    /// Kill a previous Vpn5gWpf.exe that has no main window (a zombie:
    /// hidden during quit, never exited). True when such a process was
    /// found and killed; false when the other instance has a real window
    /// (leave it alone) or no other instance exists.
    /// </summary>
    private static bool ReapZombieInstance()
    {
        try
        {
            var me = Process.GetCurrentProcess();
            foreach (var p in Process.GetProcessesByName(me.ProcessName))
            {
                if (p.Id == me.Id) continue;
                p.Refresh();
                if (p.MainWindowHandle != IntPtr.Zero) { p.Dispose(); continue; }
                if (p.HasExited) { p.Dispose(); continue; }
                try
                {
                    LogLine($"Reaping windowless zombie Vpn5gWpf.exe (pid {p.Id}).");
                    p.Kill();
                    p.WaitForExit(3000);
                }
                catch { }
                finally { p.Dispose(); }
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Kill a previous Vpn5gWpf.exe whose file version is older than
    /// this process. True when one was found and killed.
    /// </summary>
    private static bool KillOlderInstance()
    {
        try
        {
            var me = Process.GetCurrentProcess();
            var myVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            foreach (var p in Process.GetProcessesByName(me.ProcessName))
            {
                if (p.Id == me.Id) { p.Dispose(); continue; }
                try
                {
                    var path = p.MainModule?.FileName;
                    if (string.IsNullOrEmpty(path)) { p.Dispose(); continue; }
                    var fv = FileVersionInfo.GetVersionInfo(path);
                    var other = new Version(fv.FileMajorPart, fv.FileMinorPart, fv.FileBuildPart);
                    if (myVersion is not null && other < new Version(myVersion.Major, myVersion.Minor, myVersion.Build))
                    {
                        LogLine($"Killing older Vpn5gWpf.exe (pid {p.Id}, version {other}) so v{myVersion} can start.");
                        p.Kill();
                        p.WaitForExit(3000);
                        p.Dispose();
                        return true;
                    }
                }
                catch { }
                p.Dispose();
            }
        }
        catch { }
        return false;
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

    private static void LogLine(string line)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TAHA VPN 5G");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "wpf-crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}\n");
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
        // ReleaseMutex throws when this process never acquired the mutex
        // (the second-instance Shutdown() path) — swallow it.
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
