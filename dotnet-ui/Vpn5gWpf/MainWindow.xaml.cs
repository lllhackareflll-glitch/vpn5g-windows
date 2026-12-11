using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Vpn5gWpf;

// ---------------------------------------------------------------------------
// MainWindow — the native UI. Every piece of state shown here comes from a
// fresh /api/status (or /api/servers etc.) poll; nothing is trusted from a
// stale local flag. All network calls run off the UI thread; the window is
// built from cache and becomes live as data arrives (never a frozen
// progress screen).
// ---------------------------------------------------------------------------

public partial class MainWindow : Window
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "TAHA VPN 5G";
    private const string LocalAppFolder = "TAHA VPN 5G";

    private readonly ApiClient _api = new();
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _updateCheckTimer;
    private readonly DispatcherTimer _updateStatusTimer;

    private Process? _engineProcess;
    private bool _engineOwned;
    private bool _engineReady;
    private bool _quitting;
    private bool _diagnosticsUploaded;
    private bool _diagnosticsUploadInFlight;
    private DateTime _lastEngineRetryUtc = DateTime.MinValue;
    private bool _engineStartInFlight;
    private readonly object _engineStartLock = new();
    private string? _engineVersion;

    private StatusDto? _status;
    private readonly ObservableCollection<ServerDto> _servers = new();
    private readonly Dictionary<string, ServerDto> _serverById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ServerDto> _serverByUri = new(StringComparer.Ordinal);
    private bool _serversLoaded;
    private bool _serverCacheLoaded;
    private bool _refreshInFlight;
    private string? _selectedServerId;
    private string? _lastWorkingServerId;
    private string _search = "";
    private bool _connectInFlight;
    private bool _adDialogOpen;
    private string? _adServerId;
    private string? _adId;
    private bool _startupGiftAdShown;
    private DateTime _lastManualDisconnect = DateTime.MinValue;
    private int _pollFailures;
    private int _announcementSeq;
    private bool _autoStart;
    private bool _dismissedUpdate;
    private bool _updateInstalling;
    private System.Windows.Forms.NotifyIcon? _tray;
    private string _currentSession = "";

    // Bottom-nav state (Android floating nav): the visible destination.
    private string _currentTab = "home";
    private string _searchPlaceholder = "";
    private string? _recommendedServerId;
    private StreamWriter? _engineLogWriter;
    private readonly object _engineLogLock = new();

    /// <summary>
    /// The real app version, from the assembly (csproj Version 1.1.52)
    /// — never a hardcoded string. The 1.1.47 literals here used to tell
    /// Aref he had 1.1.47 and "the newest version", so the updater never
    /// prompted him.
    /// </summary>
    private static string AppVersion
    {
        get
        {
            var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? "1.1.52" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public MainWindow()
    {
        InitializeComponent();
        _autoStart = ReadAutoStart();

        AutoStartToggle.IsChecked = _autoStart;
        VersionText.Text = "v" + AppVersion;
        AboutText.Text = AppStrings.Get("about_text", AppVersion);
        ProcessInfoText.Text = $"پردازش‌ها در Task Manager: Vpn5gWpf.exe (رابط کاربری، PID {Environment.ProcessId}) و vpn5g.exe (موتور)";
        UpdateSettingsText.Text = AppStrings.Get("update_settings", AppVersion);
        _searchPlaceholder = AppStrings.Get("search_placeholder");
        SearchBox.Text = _searchPlaceholder;
        ApplyLanguage();

        // Server list: grouped (free / locked) and sorted by ping, ascending.
        var view = CollectionViewSource.GetDefaultView(_servers);
        view.SortDescriptions.Add(new SortDescription(nameof(ServerDto.PingMs), ListSortDirection.Ascending));
        view.Filter = FilterServer;
        var byGroup = new PropertyGroupDescription(nameof(ServerDto.GroupKey));
        view.GroupDescriptions.Add(byGroup);
        ServersList.ItemsSource = view;

        // Tray icon is created in SetupTray() from the Loaded handler,
        // NOT here: the WinForms NotifyIcon must not exist before the WPF
        // window's HwndSource is created (it crashed startup in CI).

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _pollTimer.Tick += async (_, _) => await PollOnceAsync();
        _updateCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _updateCheckTimer.Tick += async (_, _) => await UpdateBannerTickAsync(force: false);
        _updateStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _updateStatusTimer.Tick += async (_, _) => await UpdateStatusTickAsync();

        Loaded += async (_, _) =>
        {
            // 1.1.52: FIRST — re-send any diagnostics row a previous run
            // saved but never uploaded (app closed within seconds of the
            // failure). The file survives the exit; the POST is retried
            // here and, if killed again, on the next launch.
            _ = FlushPendingDiagnosticsAsync();
            SetupTray();
            AnimateEntrance();
            ApplyLanguage();
            await LoadServerCacheAsync();
            // 1.1.51: the poll timer starts BEFORE the engine — in 1.1.50
            // a failed engine start threw inside StartEngineAsync and
            // killed this whole handler, so the timer never started and
            // no server ever loaded until the app was reopened. The timer
            // also retries the engine (PollOnceAsync) while it is down.
            _pollTimer.Start();
            _updateCheckTimer.Start();
            await StartEngineAsync();
            // First-launch picker — AFTER the engine is up. 1.1.49
            // originally showed it modally before StartEngineAsync, which
            // blocked the engine on every fresh install (the smoke tests
            // proved it: no HTTP for 90 s, UI stuck at the picker).
            ShowLanguagePickerIfNeeded();
            await UpdateBannerTickAsync(force: false);
            await RefreshAccountTabAsync();
            await LoadProfileLinksAsync();
            await LoadAnnouncementAsync();
            await MaybeShowStartupGiftAdAsync();
        };
        Closing += MainWindow_Closing;
        Closed += (_, _) =>
        {
            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
            }
            _api.Dispose();
        };
    }


    /// <summary>
    /// Directory of the running exe. AppContext.BaseDirectory is WRONG for a
    /// single-file publish: it points at the temp extraction folder, not the
    /// folder the user installed into. Environment.ProcessPath is the real exe.
    /// </summary>
    private static string ExeDir()
    {
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) return dir;
        }
        catch { }
        return AppContext.BaseDirectory;
    }

    // ------------------------------------------------------------------ setup
    // Tray icon, created only AFTER the window is shown (Loaded).
    // Creating the WinForms NotifyIcon in the constructor — before WPF
    // creates the window's HwndSource — crashed the app on startup in CI
    // (DllNotFoundException in HwndSubclass.SetWindowLongPtrWndProc).
    // The WPF app owns the tray; the Go engine is started with
    // VPN5G_NO_TRAY=1 so there is exactly one icon.
    private void SetupTray()
    {
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Text = "TAHA VPN 5G",
            Visible = true,
            Icon = GetTrayIcon(),
        };
        var menu = new System.Windows.Forms.ContextMenuStrip { RightToLeft = System.Windows.Forms.RightToLeft.Yes };
        var connectItem = new System.Windows.Forms.ToolStripMenuItem("اتصال", null, async (_, _) => await TrayConnectAsync());
        var disconnectItem = new System.Windows.Forms.ToolStripMenuItem("قطع اتصال", null, async (_, _) => await UserDisconnectAsync("tray"));
        var showItem = new System.Windows.Forms.ToolStripMenuItem("باز کردن برنامه", null, (_, _) => ShowWindowFromTray());
        var quitItem = new System.Windows.Forms.ToolStripMenuItem("خروج", null, (_, _) => BeginQuit());
        menu.Items.Add(connectItem);
        menu.Items.Add(disconnectItem);
        menu.Items.Add(showItem);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(quitItem);
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowWindowFromTray();
    }

    private System.Drawing.Icon? GetTrayIcon()
    {
        try
        {
            var iconPath = Path.Combine(ExeDir(), "icon.ico");
            return File.Exists(iconPath) ? new System.Drawing.Icon(iconPath) : System.Drawing.SystemIcons.Application;
        }
        catch
        {
            return System.Drawing.SystemIcons.Application;
        }
    }

    private static bool ReadAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(RunValueName) is not null;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteAutoStart(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);
            var exe = Path.Combine(ExeDir(), "Vpn5gWpf.exe");
            if (on)
                key.SetValue(RunValueName, $"\"{exe}\"");
            else
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch
        {
            // Registry write denied: the toggle stays as it was.
        }
    }

    /// <summary>
    /// Servers tab filter (Android FREE/SPECIAL/SANCTIONED tabs + search
    /// on every tab): "free" = the free pool, "special" = subscriber
    /// servers (locked ones stay visible as a teaser), "sanctioned" =
    /// servers in sanctioned countries. Search matches name, country
    /// (English or Persian), flag code and protocol.
    /// </summary>
    private string _serverSection = "free";
    private readonly HashSet<string> _sanctionedCodes = new(StringComparer.OrdinalIgnoreCase);

    private bool FilterServer(object item)
    {
        if (item is not ServerDto s) return false;
        var sectionOk = _serverSection switch
        {
            "special" => !(s.Free),
            "sanctioned" => !string.IsNullOrEmpty(s.CountryCode) && _sanctionedCodes.Contains(s.CountryCode),
            _ => s.Free,
        };
        if (!sectionOk) return false;
        if (string.IsNullOrWhiteSpace(_search)) return true;
        var q = _search.Trim();
        return (s.Name?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (s.Country?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (s.CountryFa?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (s.CountryCode?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (s.Protocol?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private void ServerSectionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button b || b.Tag is not string section) return;
        _serverSection = section;
        FreeTabButton.Style = section == "free" ? (Style)FindResource("NeuPrimaryButtonStyle") : (Style)FindResource("NeuGhostButtonStyle");
        SpecialTabButton.Style = section == "special" ? (Style)FindResource("NeuPrimaryButtonStyle") : (Style)FindResource("NeuGhostButtonStyle");
        SanctionedTabButton.Style = section == "sanctioned" ? (Style)FindResource("NeuPrimaryButtonStyle") : (Style)FindResource("NeuGhostButtonStyle");
        CollectionViewSource.GetDefaultView(_servers).Refresh();
    }

    private string CachePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LocalAppFolder, "servers-cache.json");

    private async Task LoadServerCacheAsync()
    {
        _serverCacheLoaded = true;
        try
        {
            if (!File.Exists(CachePath)) return;
            var json = await File.ReadAllTextAsync(CachePath).ConfigureAwait(false);
            var list = JsonSerializer.Deserialize<List<ServerDto>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (list is null) return;
            Dispatcher.Invoke(() =>
            {
                foreach (var s in list)
                    UpsertServer(s, isCacheLoad: true);
            });
        }
        catch
        {
            // Corrupt cache: ignore and start empty; the engine fetch repopulates.
        }
    }

    private async Task SaveServerCacheAsync()
    {
        try
        {
            var list = _servers.Where(s => !string.IsNullOrEmpty(s.Id)).ToList();
            var dir = Path.GetDirectoryName(CachePath)!;
            Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(list);
            await File.WriteAllTextAsync(CachePath, json).ConfigureAwait(false);
        }
        catch
        {
            // Cache is best-effort only.
        }
    }

    // ------------------------------------------------------------ engine start
    /// <summary>
    /// Engine version handshake (1.1.50): the engine reports its version
    /// in /api/config ("v1.1.49", "v1.1.50", ...); the UI compares it with
    /// its own assembly version. A mismatch — or a missing version — means
    /// a STALE engine (e.g. 1.1.48 still running on 127.0.0.1:17890 from a
    /// previous install). Never silently adopt it: 1.1.48 serves zero
    /// servers, which is exactly the "installed 1.1.49, no servers"
    /// report. The engine version string carries a "v" prefix; the UI
    /// version does not — normalize before comparing.
    /// </summary>
    private static string NormalizeVersion(string? v)
        => (v ?? "").Trim().TrimStart('v', 'V');

    private static bool EngineVersionMatches(string? engineVersion)
    {
        var ev = NormalizeVersion(engineVersion);
        return !string.IsNullOrEmpty(ev)
            && string.Equals(ev, AppVersion, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Replace a stale engine that holds 127.0.0.1:17890: ask it to quit
    /// cleanly first (POST /api/quit), wait for the port to go quiet,
    /// then kill any remaining vpn5g.exe by name. Our own engine is not
    /// started yet at this point, so any vpn5g process here is stale by
    /// definition. Best-effort: the caller starts the bundled engine
    /// afterwards either way.
    /// </summary>
    private async Task ReplaceStaleEngineAsync()
    {
        try { await _api.QuitAsync().ConfigureAwait(false); } catch { }
        // 1.1.51: 5 s was not enough for a busy engine to exit (a stale
        // holder that is still answering makes the bundled engine exit
        // at once on its single-instance guard). Give the clean quit
        // 15 s before escalating to a kill, and the kill 10 s.
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(500).ConfigureAwait(false);
            if (await _api.GetConfigAsync().ConfigureAwait(false) is null) return;
        }
        try
        {
            foreach (var p in Process.GetProcessesByName("vpn5g"))
            {
                try { p.Kill(); } catch { }
                p.Dispose();
            }
        }
        catch { }
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500).ConfigureAwait(false);
            if (await _api.GetConfigAsync().ConfigureAwait(false) is null) return;
        }
        WriteEngineLog("stale engine still answering after quit + kill — starting bundled engine anyway");
    }

    /// <summary>
    /// 1.1.52: kill a leftover vpn5g.exe that does NOT answer the local
    /// API. Root cause of 1.1.51 failing on Aref's PC exactly like 1.1.50:
    /// 1.1.50 left an orphaned engine holding the single-instance mutex
    /// ("TAHA VPN 5G Single Instance", single_windows.go) while its HTTP
    /// server was dead. Every new bundled engine then exits at once on the
    /// guard, GetConfigAsync returns null, and ReplaceStaleEngineAsync is
    /// never reached — it only replaces an engine that ANSWERS. The UI
    /// retried the same doomed start forever (engine_unreachable), and the
    /// installer was blocked the same way: SetupMutex is the same mutex, so
    /// setup refuses to run while the invisible orphan lives, and nothing
    /// is ever registered in Control Panel. Only runs when nothing
    /// answers: a healthy engine is adopted, never killed.
    /// </summary>
    private async Task KillNonAnsweringEngineAsync()
    {
        try
        {
            var leftovers = Process.GetProcessesByName("vpn5g");
            if (leftovers.Length == 0) return;
            // Re-check right before killing: never kill an engine that answers.
            if (await _api.GetConfigAsync().ConfigureAwait(false) is not null)
            {
                foreach (var p in leftovers) p.Dispose();
                return;
            }
            foreach (var p in leftovers)
            {
                try
                {
                    WriteEngineLog($"killing non-answering leftover vpn5g.exe (pid {p.Id})");
                    p.Kill();
                }
                catch (Exception ex)
                {
                    WriteEngineLog($"kill leftover vpn5g.exe failed: {ex.Message}");
                }
                finally { p.Dispose(); }
            }
            for (var i = 0; i < 20; i++)
            {
                await Task.Delay(500).ConfigureAwait(false);
                if (Process.GetProcessesByName("vpn5g").Length == 0) return;
            }
            WriteEngineLog("leftover vpn5g.exe still present after kill — starting bundled engine anyway");
        }
        catch (Exception ex)
        {
            WriteEngineLog($"KillNonAnsweringEngineAsync failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 1.1.51: single-flight guard for the engine start. Two concurrent
    /// StartEngineAsync runs are NOT harmless: the second one can ADOPT
    /// the engine the first one just started (setting _engineOwned =
    /// false), and then /api/quit no longer shuts the WPF window down —
    /// the smoke test caught exactly that (engine quit, UI stayed alive).
    /// The poll loop retries every 10 s, so this guard is what keeps a
    /// retry from ever overlapping a start that is still running.
    /// </summary>
    private async Task StartEngineAsync()
    {
        lock (_engineStartLock)
        {
            if (_engineStartInFlight) return;
            _engineStartInFlight = true;
            _lastEngineRetryUtc = DateTime.UtcNow;
        }
        try
        {
            await StartEngineAsyncCore().ConfigureAwait(false);
        }
        finally
        {
            lock (_engineStartLock) { _engineStartInFlight = false; }
        }
    }

    private async Task StartEngineAsyncCore()
    {
        // 1.1.51: this whole body runs on thread-pool threads (every await
        // uses ConfigureAwait(false)). In 1.1.50 the failure paths set
        // EngineErrorBar.Visibility DIRECTLY from those threads, which
        // throws InvalidOperationException; the exception escaped into the
        // Loaded handler, killed it (the poll timer never started, no
        // server ever loaded, and the diagnostics upload placed AFTER the
        // throwing line never ran — hence 0 rows in the diagnostics table
        // even though the engine was down). Every UI touch below goes
        // through the dispatcher (ShowEngineError), and nothing here is
        // allowed to fault the caller anymore.
        try
        {
        SetEngineState("در حال آماده‌سازی…");
        OpenEngineLog();
        // Engine already running (started by the installer, or a previous
        // session that is still alive)? Adopt it ONLY when it reports
        // our version — a stale engine is replaced, never adopted.
        var config = await _api.GetConfigAsync().ConfigureAwait(false);
        if (config is not null)
        {
            if (EngineVersionMatches(config.Version))
            {
                _engineOwned = false;
                _engineReady = true;
                _engineVersion = config.Version;
                await RefreshServersAsync().ConfigureAwait(false);
                await RefreshPlansAsync().ConfigureAwait(false);
                await RefreshSafeModeAsync().ConfigureAwait(false);
                ScheduleEmptyListDiagnosticsCheck();
                return;
            }
            WriteEngineLog($"stale engine answering (version {config.Version ?? "?"}) — expected v{AppVersion}, replacing it");
            await ReplaceStaleEngineAsync().ConfigureAwait(false);
        }

        // 1.1.52: nothing answers — but a leftover vpn5g.exe may still
        // hold the single-instance mutex while its HTTP server is dead
        // (see KillNonAnsweringEngineAsync). Without this kill the two
        // attempts below exit at once on the guard every single time.
        await KillNonAnsweringEngineAsync().ConfigureAwait(false);

        // Start the bundled engine (up to 2 attempts: our process can
        // exit at once when the single-instance guard finds an engine
        // we have not killed yet).
        for (var attempt = 0; attempt < 2 && !_engineReady; attempt++)
        {
            if (!await StartBundledEngineAndWaitAsync().ConfigureAwait(false))
                continue;
            // The engine that finally answered must be OUR version.
            config = await _api.GetConfigAsync().ConfigureAwait(false);
            if (!EngineVersionMatches(config?.Version))
            {
                WriteEngineLog($"engine answering is not v{AppVersion} (got {config?.Version ?? "?"}) — replacing it");
                await ReplaceStaleEngineAsync().ConfigureAwait(false);
                _engineReady = false;
                continue;
            }
            _engineReady = true;
            _engineVersion = config?.Version;
        }
        if (!_engineReady)
        {
            // Diagnostics FIRST: in 1.1.50 the upload sat after the
            // cross-thread Visibility set that threw, so it never ran.
            // 1.1.52: AWAIT it. Fire-and-forget dies with the process
            // when the user closes the app seconds after the failure,
            // which is why 1.1.51 produced zero diagnostics rows from
            // Aref's PC even though the upload code ran. The POST times
            // out after ~6 s, so this cannot stall startup for long.
            WriteEngineLog("engine not ready after start attempts — uploading diagnostics");
            await UploadDiagnosticsAsync("engine_unreachable").ConfigureAwait(false);
            ShowEngineError("برنامه پاسخ نمی‌دهد.");
            return;
        }
        await RefreshServersAsync().ConfigureAwait(false);
        await RefreshPlansAsync().ConfigureAwait(false);
        await RefreshSafeModeAsync().ConfigureAwait(false);
        ScheduleEmptyListDiagnosticsCheck();
        }
        catch (Exception ex)
        {
            // Never let the startup sequence die quietly: log it, upload
            // diagnostics, show the error bar — and leave _engineReady
            // false so the poll loop retries the engine every 10 s.
            WriteEngineLog($"engine start failed: {ex.GetType().Name}: {ex.Message}");
            await UploadDiagnosticsAsync("engine_unreachable").ConfigureAwait(false);
            ShowEngineError("برنامه پاسخ نمی‌دهد.");
        }
    }

    /// <summary>
    /// Start the bundled vpn5g.exe as a child process and wait (≤30 s)
    /// for its local API. True when some engine answers afterwards (ours
    /// or an already-running one with our version — the caller re-checks
    /// the version). False when the process exited early or never
    /// answered; the caller may replace a stale holder and retry once.
    /// </summary>
    private async Task<bool> StartBundledEngineAndWaitAsync()
    {
        var exe = Path.Combine(ExeDir(), "vpn5g.exe");
        if (!File.Exists(exe))
        {
            _ = UploadDiagnosticsAsync("engine_missing");
            ShowEngineError("فایل vpn5g.exe کنار برنامه پیدا نشد.");
            return false;
        }
        try
        {
            var start = new ProcessStartInfo(exe)
            {
                WorkingDirectory = ExeDir(),
                UseShellExecute = false,
                CreateNoWindow = true,
                // 1.1.49: the engine's stdout/stderr used to be discarded
                // entirely (no redirect), so its log lines — including
                // every refresh result — were lost. Capture them to
                // %LOCALAPPDATA%\TAHA VPN 5G\engine.log.
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment["VPN5G_NO_BROWSER"] = "1";
            start.Environment["VPN5G_NO_TRAY"] = "1";
            _engineProcess = Process.Start(start);
            _engineOwned = true;
            OpenEngineLog();
            WriteEngineLog($"engine started (pid {_engineProcess?.Id})");
            if (_engineProcess is not null)
            {
                _engineProcess.OutputDataReceived += (_, e) => { if (e.Data is not null) WriteEngineLog(e.Data); };
                _engineProcess.ErrorDataReceived += (_, e) => { if (e.Data is not null) WriteEngineLog("ERR " + e.Data); };
                try
                {
                    _engineProcess.BeginOutputReadLine();
                    _engineProcess.BeginErrorReadLine();
                }
                catch { /* Engine already gone — the poll loop reports it. */ }
            }
            // If the engine we started quits cleanly (POST /api/quit
            // exits 0), the UI has no engine anymore — quit the whole
            // app. A crash (non-zero) leaves the window open so the
            // poll error bar + retry can handle it. _engineReady guards
            // the startup race where the single-instance guard exits
            // because another engine is already running.
            var engine = _engineProcess;
            if (engine is not null)
            {
                engine.EnableRaisingEvents = true;
                engine.Exited += (s, _) =>
                {
                    if (s is Process p)
                    {
                        WriteEngineLog($"engine exited (code {p.ExitCode})");
                        if (p.ExitCode == 0 && _engineOwned && _engineReady && !_quitting)
                            Dispatcher.Invoke(() => System.Windows.Application.Current?.Shutdown());
                    }
                };
            }
        }
        catch (Exception ex)
        {
            // 1.1.52: a launch failure is usually the engine binary being
            // blocked (antivirus/Defender quarantining the unsigned
            // vpn5g.exe) or removed — surface the real reason instead of
            // a bare "could not start", and carry it into diagnostics
            // (the exception text lands in the log tail of the row).
            WriteEngineLog($"engine launch failed: {ex.GetType().Name}: {ex.Message}");
            _ = UploadDiagnosticsAsync("engine_launch_failed");
            ShowEngineError("موتور شروع نشد — ممکن است آنتی‌ویروس فایل vpn5g.exe را مسدود کرده باشد.");
            return false;
        }

        // Wait for the local API (up to 30 s), polling every 500 ms.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (_engineProcess?.HasExited == true)
            {
                var exitCode = _engineProcess.ExitCode;
                // The engine's own single-instance guard may have exited
                // because another copy is already running — re-check once.
                var running = await _api.GetConfigAsync().ConfigureAwait(false);
                if (running is not null)
                {
                    if (EngineVersionMatches(running.Version))
                    {
                        _engineReady = true;
                        _engineOwned = false;
                        return true;
                    }
                    // A STALE engine holds the port — the caller replaces
                    // it and retries; never adopt it here.
                    WriteEngineLog($"our engine exited: stale engine (version {running.Version ?? "?"}) holds the port");
                    return false;
                }
                // 1.1.52: the exit code is the concrete clue (1 = the
                // engine itself refused to start, e.g. port bind failed;
                // a blocked binary usually fails earlier, at Process.Start).
                WriteEngineLog($"engine exited early (code {exitCode}) before answering the local API");
                _ = UploadDiagnosticsAsync("engine_unreachable");
                ShowEngineError($"موتور زود بسته شد (کد خروج {exitCode}).");
                return false;
            }
            var cfg = await _api.GetConfigAsync().ConfigureAwait(false);
            if (cfg is not null) return true;
            await Task.Delay(500).ConfigureAwait(false);
        }
        WriteEngineLog("engine started but never answered the local API within 30 s");
        _ = UploadDiagnosticsAsync("engine_unreachable");
        ShowEngineError("موتور شروع شد ولی پاسخ نداد.");
        return false;
    }

    private void SetEngineState(string text)
    {
        Dispatcher.Invoke(() =>
        {
            StatusBarText.Text = text;
        });
    }

    /// <summary>
    /// 1.1.51: the ONLY way engine-start code shows the error bar. Every
    /// failure path runs on a thread-pool thread (ConfigureAwait(false)),
    /// and setting EngineErrorBar.Visibility directly from one throws
    /// InvalidOperationException — in 1.1.50 that throw killed the Loaded
    /// handler, so the poll timer never started and no server ever loaded
    /// until reopen. This routes the touch through the dispatcher, so it
    /// can never throw that way again.
    /// </summary>
    private void ShowEngineError(string message)
    {
        try
        {
            Dispatcher.Invoke(() =>
            {
                EngineErrorBar.Visibility = Visibility.Visible;
                // 1.1.52: the bar itself shows the concrete reason
                // (missing / blocked / exited / no answer) instead of
                // always repeating the generic line.
                EngineErrorText.Text = message;
                StatusBarText.Text = message;
            });
        }
        catch { /* Window closing — the poll loop reports it. */ }
    }

    // ------------------------------------------------------------ engine log
    /// <summary>
    /// Engine log file: %LOCALAPPDATA%\TAHA VPN 5G\engine.log — the
    /// engine's stdout/stderr, appended. Readable while the app runs
    /// (FileShare.Read) so a support log can be copied live.
    /// </summary>
    private void OpenEngineLog()
    {
        if (_engineLogWriter is not null) return;
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LocalAppFolder);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "engine.log");
            _engineLogWriter = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        }
        catch { /* Logging is best-effort; the app works without it. */ }
    }

    private void WriteEngineLog(string line)
    {
        lock (_engineLogLock)
        {
            try { _engineLogWriter?.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}"); } catch { }
        }
    }

    // ------------------------------------------------------------ diagnostics
    /// <summary>
    /// Automatic diagnostics upload, UI side (1.1.50 — Aref's order:
    /// "check the log without me sending it"). The engine uploads by
    /// itself when its list stays empty; the UI uploads when the ENGINE
    /// is unreachable (the case the engine cannot cover). Best-effort,
    /// once per session, never blocks the UI. No secrets: counts +
    /// refresh status + a filtered tail of engine.log only.
    /// </summary>
    private async Task UploadDiagnosticsAsync(string reason)
    {
        // 1.1.52: the flag used to be set BEFORE the attempt, so a single
        // failed POST (network blip, or the process exiting mid-upload)
        // silenced diagnostics for the whole run. The flag is now set only
        // on success, and a concurrent second call skips while one is in
        // flight instead of writing a duplicate row. The poll loop retries
        // the engine start every 10 s, so a failed upload is re-attempted
        // on the next failure instead of being lost forever.
        lock (_engineStartLock)
        {
            if (_diagnosticsUploaded || _diagnosticsUploadInFlight) return;
            _diagnosticsUploadInFlight = true;
        }
        try
        {
            // 1.1.52: save FIRST, before any await — if the process dies
            // in the lines below (or the user closes the app seconds
            // after the failure), the row still exists on disk for the
            // next launch to re-send. A fire-and-forget call runs this
            // synchronous prefix immediately, before its first await.
            SavePendingDiagnostics(ApiClient.BuildDiagnosticsJson(reason, AppVersion, null, null,
                _servers.Count, 0, 0, null, ReadEngineLogTail()));
            string? engineVersion = null;
            string? deviceId = null;
            int fetched = 0, published = 0;
            string? refreshError = null;
            try
            {
                var status = await _api.GetStatusAsync().ConfigureAwait(false);
                engineVersion = status?.Version;
                var servers = await _api.GetServersAsync().ConfigureAwait(false);
                if (servers?.Refresh is not null)
                {
                    fetched = servers.Refresh.Fetched;
                    published = servers.Refresh.Published;
                    refreshError = servers.Refresh.Error;
                }
                var device = await _api.GetDeviceIdAsync().ConfigureAwait(false);
                deviceId = device?.DeviceId;
            }
            catch { /* Engine unreachable — that IS the diagnostic. */ }
            var json = ApiClient.BuildDiagnosticsJson(reason, AppVersion, engineVersion, deviceId,
                _servers.Count, fetched, published, refreshError, ReadEngineLogTail());
            SavePendingDiagnostics(json);
            var ok = await _api.UploadDiagnosticsJsonAsync(json).ConfigureAwait(false);
            if (ok)
            {
                DeletePendingDiagnostics();
                lock (_engineStartLock) { _diagnosticsUploaded = true; }
            }
            WriteEngineLog(ok
                ? $"diagnostics uploaded ({reason})"
                : $"diagnostics upload failed ({reason}) — saved to pending file, will retry on the next engine failure or launch");
        }
        catch { /* Best-effort only. */ }
        finally
        {
            lock (_engineStartLock) { _diagnosticsUploadInFlight = false; }
        }
    }

    private string PendingDiagnosticsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LocalAppFolder, "pending-diagnostics.json");

    /// <summary>Synchronously save a diagnostics payload so it survives a process exit. Best-effort.</summary>
    private void SavePendingDiagnostics(string json)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PendingDiagnosticsPath)!);
            File.WriteAllText(PendingDiagnosticsPath, json);
        }
        catch { /* Best-effort only. */ }
    }

    private void DeletePendingDiagnostics()
    {
        try { if (File.Exists(PendingDiagnosticsPath)) File.Delete(PendingDiagnosticsPath); } catch { }
    }

    /// <summary>
    /// 1.1.52: re-send a diagnostics row a previous run saved but never
    /// uploaded (app closed within seconds of the failure). Fire-and-forget
    /// is safe here: the file stays until a POST succeeds, so a killed
    /// flush just retries on the next launch.
    /// </summary>
    private async Task FlushPendingDiagnosticsAsync()
    {
        try
        {
            if (!File.Exists(PendingDiagnosticsPath)) return;
            var json = await File.ReadAllTextAsync(PendingDiagnosticsPath).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) { DeletePendingDiagnostics(); return; }
            if (await _api.UploadDiagnosticsJsonAsync(json).ConfigureAwait(false))
            {
                DeletePendingDiagnostics();
                WriteEngineLog("pending diagnostics from previous run uploaded");
            }
        }
        catch { /* Best-effort only. */ }
    }

    /// <summary>
    /// 30 s after the engine is ready, check whether the engine still
    /// answers: if /api/servers does not answer at all, the engine-side
    /// uploader cannot run, so the UI uploads instead. 1.1.51: also
    /// upload when the engine answers but the list is still empty after
    /// 30 s (reason "empty_server_list") — the engine-side uploader only
    /// covers a stale engine that never got our code, so the UI is the
    /// belt-and-braces for that case too.
    /// </summary>
    private void ScheduleEmptyListDiagnosticsCheck()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            if (_quitting) return;
            try
            {
                var servers = await _api.GetServersAsync().ConfigureAwait(false);
                if (servers is null)
                    await UploadDiagnosticsAsync("engine_unreachable").ConfigureAwait(false);
                else if (servers.Servers.Count == 0)
                    await UploadDiagnosticsAsync("empty_server_list").ConfigureAwait(false);
            }
            catch { /* Best-effort only. */ }
        });
    }

    /// <summary>
    /// Last ~120 lines of %LOCALAPPDATA%\TAHA VPN 5G\engine.log,
    /// secret-filtered like the engine's own ring (diagnostics.go):
    /// any line containing "://" (a config URI carries passwords) or a
    /// secret word is dropped. Reads with FileShare.ReadWrite because
    /// the writer holds the file open.
    /// </summary>
    private static List<string> ReadEngineLogTail()
    {
        var tail = new List<string>();
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LocalAppFolder);
            var path = Path.Combine(dir, "engine.log");
            if (!File.Exists(path)) return tail;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var size = (int)Math.Min(fs.Length, 64 * 1024);
            if (size <= 0) return tail;
            var buf = new byte[size];
            fs.Seek(-size, SeekOrigin.End);
            _ = fs.Read(buf, 0, size);
            var lines = System.Text.Encoding.UTF8.GetString(buf).Split('\n');
            var start = Math.Max(0, lines.Length - 120);
            for (var i = start; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd('\r');
                if (line.Length == 0) continue;
                var lower = line.ToLowerInvariant();
                if (lower.Contains("://") || lower.Contains("password") || lower.Contains("token")
                    || lower.Contains("secret") || lower.Contains("apikey") || lower.Contains("api_key")
                    || lower.Contains("authorization") || lower.Contains("bearer")) continue;
                tail.Add(line.Length > 300 ? line[..300] : line);
            }
        }
        catch { /* Best-effort only. */ }
        return tail;
    }

    // ------------------------------------------------------------ language
    /// <summary>
    /// First-launch language picker (Android 1.1.41 parity): shows once.
    /// Non-modal on purpose: a modal dialog would block the UI thread and
    /// gate everything behind it (1.1.49 proved this blocks engine start
    /// on a fresh install). 1.1.51: the main window is NOT disabled while
    /// the picker is open — in 1.1.50 IsEnabled=false left the window
    /// looking dead (and unopenable) whenever the picker was missed or
    /// sat behind the window; the picker is Topmost instead, and Persian
    /// is the default if it is closed without a choice. The engine and
    /// timers keep running behind it either way.
    /// </summary>
    private void ShowLanguagePickerIfNeeded()
    {
        if (AppStrings.LoadSaved() is string saved)
        {
            AppStrings.SetLanguage(saved);
            return;
        }
        var picker = new LanguagePickerWindow { Owner = this, Topmost = true };
        picker.Closed += (_, _) =>
        {
            if (picker.SelectedLanguage is string code)
            {
                AppStrings.SetLanguage(code);
                AppStrings.Save(code);
            }
            else
            {
                AppStrings.SetLanguage(AppStrings.DefaultLanguage);
                AppStrings.Save(AppStrings.DefaultLanguage);
            }
            ApplyLanguage();
        };
        picker.Show();
    }

    /// <summary>
    /// Applies the current language to the main chrome (nav, tabs,
    /// titles, buttons, status lines). Secondary descriptions stay
    /// Persian for now. Called on the UI thread.
    /// </summary>
    private void ApplyLanguage()
    {
        HomeNavButton.Content = "🏠 " + AppStrings.Get("nav_home");
        ServersNavButton.Content = "🌐 " + AppStrings.Get("nav_servers");
        PremiumNavButton.Content = "✨ " + AppStrings.Get("nav_premium");
        AccountNavButton.Content = "👤 " + AppStrings.Get("nav_account");
        SettingsNavButton.Content = "⚙️ " + AppStrings.Get("nav_settings");
        FreeTabButton.Content = AppStrings.Get("tab_free");
        SpecialTabButton.Content = AppStrings.Get("tab_special");
        SanctionedTabButton.Content = AppStrings.Get("tab_sanctioned");
        RefreshServersButton.Content = AppStrings.Get("refresh_list");
        GiftOpenButton.Content = AppStrings.Get("gift_open");
        GiftRedeemButton.Content = AppStrings.Get("gift_redeem");
        RedeemButton.Content = AppStrings.Get("redeem_button");
        LoginButton.Content = AppStrings.Get("login");
        SignupButton.Content = AppStrings.Get("signup");
        ForgotButton.Content = AppStrings.Get("forgot");
        LogoutButton.Content = AppStrings.Get("logout");
        CheckUpdateButton.Content = AppStrings.Get("check_update");
        OpenFolderButton.Content = AppStrings.Get("open_folder");
        EmptyRetryButton.Content = AppStrings.Get("retry");
        DeviceCopyButton.Content = AppStrings.Get("copy");
        RecommendedConnectButton.Content = AppStrings.Get("connect");
        RecommendedLabel.Text = AppStrings.Get("recommended_label");
        PremiumTitle.Text = AppStrings.Get("premium_title");
        RedeemTitle.Text = AppStrings.Get("redeem_title");
        PlansTitle.Text = AppStrings.Get("plans_title");
        BuyTitle.Text = AppStrings.Get("buy_title");
        AuthTitle.Text = AppStrings.Get("auth_title");
        SessionTitle.Text = AppStrings.Get("session_title");
        LinksTitle.Text = AppStrings.Get("links_title");
        AutoStartTitle.Text = AppStrings.Get("autostart_title");
        UpdateTitle.Text = AppStrings.Get("update_title");
        AboutTitle.Text = AppStrings.Get("about_title");
        DeviceIdLabel.Text = AppStrings.Get("device_label");
        AboutText.Text = AppStrings.Get("about_text", AppVersion);
        UpdateSettingsText.Text = AppStrings.Get("update_settings", AppVersion);
        _searchPlaceholder = AppStrings.Get("search_placeholder");
        if (string.IsNullOrWhiteSpace(SearchBox.Text) || SearchBox.Text == AppStrings.Get("search_placeholder"))
            SearchBox.Text = _searchPlaceholder;
        if (_status is not null)
            RenderStatus(_status);
    }

    // ------------------------------------------------------------ bottom nav
    /// <summary>
    /// Android floating bottom nav: five destinations switch content
    /// panels with a fade + slide (Android: fadeIn 300ms +
    /// slideInHorizontally 1/3, fadeOut 200ms). Per-tab refreshes match
    /// the old TabControl behaviour.
    /// </summary>
    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string tab)
            SwitchTab(tab);
    }

    private void SwitchTab(string tab)
    {
        _currentTab = tab;
        HomeContent.Visibility = tab == "home" ? Visibility.Visible : Visibility.Collapsed;
        ServersContent.Visibility = tab == "servers" ? Visibility.Visible : Visibility.Collapsed;
        PremiumContent.Visibility = tab == "premium" ? Visibility.Visible : Visibility.Collapsed;
        AccountContent.Visibility = tab == "account" ? Visibility.Visible : Visibility.Collapsed;
        SettingsContent.Visibility = tab == "settings" ? Visibility.Visible : Visibility.Collapsed;
        HomeNavButton.Style = tab == "home" ? (Style)FindResource("NeuPrimaryButtonStyle") : (Style)FindResource("NeuGhostButtonStyle");
        ServersNavButton.Style = tab == "servers" ? (Style)FindResource("NeuPrimaryButtonStyle") : (Style)FindResource("NeuGhostButtonStyle");
        PremiumNavButton.Style = tab == "premium" ? (Style)FindResource("NeuPrimaryButtonStyle") : (Style)FindResource("NeuGhostButtonStyle");
        AccountNavButton.Style = tab == "account" ? (Style)FindResource("NeuPrimaryButtonStyle") : (Style)FindResource("NeuGhostButtonStyle");
        SettingsNavButton.Style = tab == "settings" ? (Style)FindResource("NeuPrimaryButtonStyle") : (Style)FindResource("NeuGhostButtonStyle");
        FrameworkElement shown = tab switch
        {
            "servers" => ServersContent,
            "premium" => PremiumContent,
            "account" => AccountContent,
            "settings" => SettingsContent,
            _ => HomeContent,
        };
        // 1.1.51: a tab tap must NEVER leave a panel or the nav invisible.
        // In 1.1.50 every panel and the nav carried a base Opacity of 0
        // and were only held visible by a HoldEnd animation clock — once
        // a clock dropped (rapid taps, collapsed mid-animation), the panel
        // and the whole nav vanished until the next tap re-animated them.
        // Clear any stale clock and force full opacity here, every time.
        shown.BeginAnimation(OpacityProperty, null);
        shown.Opacity = 1;
        BottomNav.BeginAnimation(OpacityProperty, null);
        BottomNav.Opacity = 1;
        AnimateTabSwitch(shown);
        if (tab == "premium" || tab == "account") _ = RefreshAccountTabAsync();
        if (tab == "servers")
        {
            // 1.1.50: navigation is decoupled from the refresh — the tab
            // is already visible above; the refresh is posted to the
            // dispatcher queue so nothing in it can delay the paint.
            // And the page is never blank while loading: show the state
            // immediately when the list is still empty.
            if (_servers.Count == 0)
            {
                EmptyState.Visibility = Visibility.Visible;
                EmptyStateText.Text = AppStrings.Get("empty_loading");
            }
            Dispatcher.BeginInvoke(new Action(() => _ = RefreshServersAsync()),
                System.Windows.Threading.DispatcherPriority.Background);
        }
        if (tab == "home") _ = LoadAnnouncementAsync();
    }

    // 1.1.51: slide-only, NO opacity animation. In 1.1.50 this set
    // el.Opacity = 0 and animated it back to 1 with a HoldEnd clock —
    // the base value stayed 0, so a dropped clock left the panel
    // invisible (blank tab) until the next tap. A transform can never
    // hide the panel.
    private void AnimateTabSwitch(FrameworkElement el)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        if (el.RenderTransform is TranslateTransform tt) tt.X = 24;
        if (el.RenderTransform is TranslateTransform t2)
            t2.BeginAnimation(TranslateTransform.XProperty, new System.Windows.Media.Animation.DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(300))
            {
                EasingFunction = ease,
            });
    }

    // --------------------------------------------------------------- polling
    private bool _pollInFlight;
    private async Task PollOnceAsync()
    {
        if (_pollInFlight) return;
        _pollInFlight = true;
        try
        {
            // 1.1.51: the engine is retried while it is down — in 1.1.50 a
            // failed start was permanent until the user closed and reopened
            // the app (the Loaded handler had died, and nothing retried).
            // Retry at most once per 10 s; the guard below also restores
            // any panel/nav that a dropped animation clock left invisible.
            if (!_engineReady)
            {
                RestoreVisiblePanels();
                if (DateTime.UtcNow - _lastEngineRetryUtc >= TimeSpan.FromSeconds(10))
                {
                    _lastEngineRetryUtc = DateTime.UtcNow;
                    await StartEngineAsync().ConfigureAwait(false);
                }
                return;
            }
            var status = await _api.GetStatusAsync().ConfigureAwait(false);
            if (status is null)
            {
                _pollFailures++;
                if (_pollFailures >= 3)
                {
                    // PollOnceAsync resumes on a thread-pool thread after
                    // ConfigureAwait(false): every UI touch must go through
                    // the Dispatcher, or WPF throws InvalidOperationException
                    // ("The calling thread cannot access this object") and
                    // the app dies ~2s after launch. (1.1.46 crash fix.)
                    Dispatcher.Invoke(() =>
                    {
                        _engineVersion = null;
                        EngineErrorBar.Visibility = Visibility.Visible;
                        StatusBarText.Text = "ارتباط با برنامه قطع شد.";
                    });
                }
                return;
            }
            _pollFailures = 0;
            _status = status;
            Dispatcher.Invoke(() =>
            {
                _engineVersion = status.Version;
                EngineErrorBar.Visibility = Visibility.Collapsed;
                RenderStatus(status);
                RestoreVisiblePanels();
                var enginePid = _engineProcess is not null && !_engineProcess.HasExited ? _engineProcess.Id.ToString() : "—";
                ProcessInfoText.Text = $"پردازش‌ها در Task Manager: Vpn5gWpf.exe (رابط کاربری، PID {Environment.ProcessId}) و vpn5g.exe (موتور، PID {enginePid}) — نسخهٔ موتور: {status.Version ?? "؟"}";
            });
            if (status.Connected && !string.IsNullOrEmpty(status.ServerId))
                _lastWorkingServerId = status.ServerId;

            if (_servers.Count == 0 || _serversLoaded == false)
                await RefreshServersAsync().ConfigureAwait(false);
        }
        finally
        {
            _pollInFlight = false;
        }
    }

    /// <summary>
    /// 1.1.51: safety net for the vanished-panel/nav bug. If any visible
    /// content panel or the bottom nav ever reads Opacity &lt; 1 (a stale
    /// HoldEnd animation clock from 1.1.50, or any future animation
    /// hazard), clear the clock and force it fully visible. Must run on
    /// the UI thread (or via Dispatcher.Invoke from a pool thread).
    /// </summary>
    private void RestoreVisiblePanels()
    {
        try
        {
            Dispatcher.Invoke(() =>
            {
                foreach (var panel in new FrameworkElement[] { HomeContent, ServersContent, PremiumContent, AccountContent, SettingsContent })
                {
                    if (panel.Visibility == Visibility.Visible && panel.Opacity < 1)
                    {
                        panel.BeginAnimation(OpacityProperty, null);
                        panel.Opacity = 1;
                    }
                }
                if (BottomNav.Opacity < 1)
                {
                    BottomNav.BeginAnimation(OpacityProperty, null);
                    BottomNav.Opacity = 1;
                }
            });
        }
        catch { /* Window closing. */ }
    }

    private void RenderStatus(StatusDto s)
    {
        if (s.Connected)
        {
            StatusText.Text = AppStrings.Get("status_connected");
            PowerButton.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0xA0, 0x8E));
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0xA0, 0x8E));
            var name = string.IsNullOrWhiteSpace(s.ServerName) ? "" : s.ServerName;
            var country = string.IsNullOrWhiteSpace(s.Country) ? "" : " — " + s.Country;
            ServerLine.Text = string.IsNullOrWhiteSpace(name)
                ? $"{AppStrings.Get("status_connected")} — {s.ServerId}"
                : $"{AppStrings.Get("status_connected")}: {name}{country}";
            SpeedsPanel.Visibility = s.SpeedsAvailable ? Visibility.Visible : Visibility.Collapsed;
            SpeedDown.Text = FormatSpeed(s.DownBps);
            SpeedUp.Text = FormatSpeed(s.UpBps);
            StatusBarSpeeds.Text = s.SpeedsAvailable ? $"⬇ {FormatSpeed(s.DownBps)}  ⬆ {FormatSpeed(s.UpBps)}" : "";
            CountdownPanel.Visibility = s.RemainingSeconds is not null ? Visibility.Visible : Visibility.Collapsed;
            if (s.RemainingSeconds is not null)
                CountdownTime.Text = TimeSpan.FromSeconds(s.RemainingSeconds.Value).ToString(@"mm\:ss");
            UnlimitedNote.Visibility = s.Unlimited ? Visibility.Visible : Visibility.Collapsed;
            StatusBarText.Text = AppStrings.Get("status_connected") + (string.IsNullOrWhiteSpace(name) ? "" : " — " + name);
        }
        else
        {
            // While the engine is failing over to the standby config, show
            // "reconnecting" instead of "disconnected" — the tunnel is
            // coming back on its own, not dead.
            var reconnecting = s.Reconnecting;
            StatusText.Text = reconnecting ? AppStrings.Get("status_reconnecting") : AppStrings.Get("status_disconnected");
            PowerButton.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2C, 0x31, 0x38));
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x94, 0xA3, 0xB8));
            ServerLine.Text = reconnecting
                ? AppStrings.Get("reconnecting_detail")
                : (_selectedServerId is not null
                    ? AppStrings.Get("server_selected")
                    : AppStrings.Get("no_server_selected"));
            SpeedsPanel.Visibility = Visibility.Collapsed;
            CountdownPanel.Visibility = Visibility.Collapsed;
            UnlimitedNote.Visibility = Visibility.Collapsed;
            StatusBarSpeeds.Text = "";
            StatusBarText.Text = reconnecting
                ? AppStrings.Get("status_reconnecting")
                : AppStrings.Get("statusbar_disconnected");
        }
    }

    private static string FormatSpeed(long bps)
    {
        if (bps <= 0) return "0 B/s";
        double v = bps / 8.0;
        string[] units = { "B/s", "KB/s", "MB/s", "GB/s" };
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return v >= 100 ? $"{v:F0} {units[i]}" : $"{v:F1} {units[i]}";
    }

    // ------------------------------------------------------------ server list
    private async Task RefreshServersAsync()
    {
        if (_refreshInFlight) return;
        _refreshInFlight = true;
        try
        {
            var res = await _api.GetServersAsync().ConfigureAwait(false);
            if (res is null)
            {
                // 1.1.50: the engine did not answer at all — say so on the
                // Servers page instead of leaving "در حال بررسی…" forever
                // with an empty list and no retry.
                Dispatcher.Invoke(() =>
                {
                    ServersCountText.Text = AppStrings.Get("empty_engine_unreachable");
                    UpdateEmptyState(null);
                });
                return;
            }
            Dispatcher.Invoke(() =>
            {
                foreach (var s in res.Servers)
                    UpsertServer(s, isCacheLoad: false);
                _sanctionedCodes.Clear();
                foreach (var g in res.GroupsSanctioned)
                    if (!string.IsNullOrEmpty(g.Code)) _sanctionedCodes.Add(g.Code);
                if (res.Groups.Count > 0)
                {
                    _safeModeCountries = res.Groups;
                    if (SafeModeCountryCombo.ItemsSource is null)
                        SafeModeCountryCombo.ItemsSource = _safeModeCountries;
                }
                _serversLoaded = true;
                ServersCountText.Text = res.Refreshing
                    ? $"{_servers.Count} سرور — در حال بروزرسانی…"
                    : $"{_servers.Count} سرور — آخرین بروزرسانی {FormatUpdatedAt(res.UpdatedAt)}";
                UpdateRecommendedCard();
                UpdateEmptyState(res);
                _ = SaveServerCacheAsync();
            });
        }
        finally
        {
            _refreshInFlight = false;
        }
    }

    private static string FormatUpdatedAt(string? updatedAt)
    {
        if (string.IsNullOrWhiteSpace(updatedAt)) return "—";
        if (DateTimeOffset.TryParse(updatedAt, out var t))
            return t.LocalDateTime.ToString("HH:mm");
        return updatedAt;
    }

    /// <summary>
    /// Merge, never replace: a server already in the list keeps its row
    /// (fresh ping / free / allowed overwrite in place via INPC); a new
    /// server is appended; nothing is ever removed by a refresh.
    /// </summary>
    private void UpsertServer(ServerDto fresh, bool isCacheLoad)
    {
        ServerDto? existing = null;
        if (!string.IsNullOrEmpty(fresh.Id) && _serverById.TryGetValue(fresh.Id, out var byId))
            existing = byId;
        else if (!string.IsNullOrEmpty(fresh.Uri) && _serverByUri.TryGetValue(fresh.Uri, out var byUri))
            existing = byUri;

        if (existing is not null)
        {
            if (fresh.PingMs > 0) existing.PingMs = fresh.PingMs;
            existing.Free = fresh.Free;
            existing.Allowed = fresh.Allowed;
            if (!string.IsNullOrWhiteSpace(fresh.Name)) existing.Name = fresh.Name;
            if (!string.IsNullOrWhiteSpace(fresh.Country)) existing.Country = fresh.Country;
            if (!string.IsNullOrWhiteSpace(fresh.CountryFa)) existing.CountryFa = fresh.CountryFa;
            if (!string.IsNullOrWhiteSpace(fresh.Flag)) existing.Flag = fresh.Flag;
            if (!string.IsNullOrWhiteSpace(fresh.CountryCode)) existing.CountryCode = fresh.CountryCode;
            existing.TlsProven = fresh.TlsProven;
            if (!string.IsNullOrWhiteSpace(fresh.Protocol)) existing.Protocol = fresh.Protocol;
            return;
        }
        _servers.Add(fresh);
        if (!string.IsNullOrEmpty(fresh.Id)) _serverById[fresh.Id] = fresh;
        if (!string.IsNullOrEmpty(fresh.Uri)) _serverByUri[fresh.Uri] = fresh;
    }

    // ------------------------------------------------------- connect/disconnect
    private async void PowerButton_Click(object sender, RoutedEventArgs e)
    {
        // The engine is already failing over — don't start a second connect.
        if (_status?.Reconnecting == true) return;
        if (_status?.Connected == true)
        {
            await UserDisconnectAsync("power");
            return;
        }
        var id = _selectedServerId ?? _lastWorkingServerId;
        await TryConnectAsync(id);
    }

    private async Task TrayConnectAsync()
    {
        // The engine is already failing over — don't start a second connect.
        if (_status?.Reconnecting == true) return;
        // Tray connect: if the user already disconnected manually (less than
        // 5 s ago), do nothing — manual disconnect must stick.
        if ((DateTime.UtcNow - _lastManualDisconnect).TotalSeconds < 5) return;
        var result = await _api.ConnectAsync(_selectedServerId ?? _lastWorkingServerId).ConfigureAwait(false);
        if (result.Ok) return;
        if (result.Error == "ad_required" && result.Ad is not null)
        {
            Dispatcher.Invoke(() =>
            {
                _adServerId = _selectedServerId ?? _lastWorkingServerId;
                ShowAdDialog(result.Ad!, result.DurationSeconds);
            });
            return;
        }
        // Any other failure: show the window with the error (never silent).
        Dispatcher.Invoke(() =>
        {
            ShowWindowFromTray();
            HomeErrorText.Text = result.Error switch
            {
                "vip" => "این سرور ویژه است؛ از طریق ربات اشتراک بخرید.",
                _ => "اتصال ناموفق بود؛ سرور دیگری را امتحان کنید.",
            };
            HomeErrorText.Visibility = Visibility.Visible;
        });
    }

    private async Task TryConnectAsync(string? serverId)
    {
        if (_connectInFlight) return;
        _connectInFlight = true;
        HomeErrorText.Visibility = Visibility.Collapsed;
        try
        {
            var result = await _api.ConnectAsync(serverId).ConfigureAwait(false);
            if (result.Ok)
            {
                _selectedServerId = serverId;
                return;
            }
            if (result.Error == "ad_required" && result.Ad is not null)
            {
                Dispatcher.Invoke(() =>
                {
                    _adServerId = serverId;
                    ShowAdDialog(result.Ad!, result.DurationSeconds);
                });
                return;
            }
            if (result.Error == "vip")
            {
                Dispatcher.Invoke(() =>
                {
                    VipNote.Visibility = Visibility.Visible;
                    HomeErrorText.Text = "این سرور VIP است.";
                    HomeErrorText.Visibility = Visibility.Visible;
                });
                return;
            }
            // Other failure: fall back once to the last working server.
            if (_lastWorkingServerId is not null && _lastWorkingServerId != serverId)
            {
                var retry = await _api.ConnectAsync(_lastWorkingServerId).ConfigureAwait(false);
                if (retry.Ok)
                {
                    Dispatcher.Invoke(() =>
                    {
                        HomeErrorText.Text = "اتصال به سرور جدید ناموفق بود؛ به سرور قبلی برگشتید.";
                        HomeErrorText.Visibility = Visibility.Visible;
                    });
                    return;
                }
            }
            Dispatcher.Invoke(() =>
            {
                HomeErrorText.Text = "اتصال ناموفق بود؛ سرور دیگری را امتحان کنید.";
                HomeErrorText.Visibility = Visibility.Visible;
            });
        }
        finally
        {
            _connectInFlight = false;
        }
    }

    // ------------------------------------------------------- startup gift ad
    /// <summary>
    /// Startup gift ad (Android 1.1.43 parity): the gift ad is the FIRST ad
    /// after every app start, for free users while due (~5 s, 3 completed
    /// views per device). Watching it only records the view — it never
    /// triggers a connect. Once per app start, best effort: if the engine's
    /// remote config hasn't arrived yet, the ad simply stays due for the
    /// next start.
    /// </summary>
    private async Task MaybeShowStartupGiftAdAsync()
    {
        if (_startupGiftAdShown) return;
        _startupGiftAdShown = true;
        var res = await _api.GetStartupGiftAdAsync().ConfigureAwait(false);
        if (res?.Ad is null) return;
        Dispatcher.Invoke(() => ShowStartupGiftAdDialog(res.Ad!, res.DurationSeconds));
    }

    private void ShowStartupGiftAdDialog(AdDto ad, int durationSeconds)
    {
        if (_adDialogOpen) return; // a connect ad is showing; the gift stays due for next start
        _adDialogOpen = true;
        var dlg = new AdWindow(_api, ad, durationSeconds) { Owner = this };
        dlg.Completed += async (_, _) =>
        {
            _adDialogOpen = false;
            if (ad.Id is not null) await _api.StartupAdViewedAsync(ad.Id).ConfigureAwait(false);
        };
        dlg.Cancelled += (_, _) => { _adDialogOpen = false; };
        dlg.Show();
    }

    private void ShowAdDialog(AdDto ad, int durationSeconds)
    {
        if (_adDialogOpen) return;
        _adDialogOpen = true;
        _adId = ad.Id;
        var dlg = new AdWindow(_api, ad, durationSeconds) { Owner = this };
        dlg.Completed += async (_, _) =>
        {
            _adDialogOpen = false;
            if (_adId is not null) await _api.AdsViewedAsync(_adId).ConfigureAwait(false);
            await TryConnectAsync(_adServerId).ConfigureAwait(false);
        };
        dlg.Cancelled += (_, _) => { _adDialogOpen = false; };
        dlg.Show();
    }

    /// <summary>
    /// Manual disconnect: sets the stick flag synchronously so nothing
    /// auto-reconnects afterwards (no watchdog, no tray reconnect).
    /// </summary>
    private async Task UserDisconnectAsync(string source)
    {
        _lastManualDisconnect = DateTime.UtcNow;
        await _api.DisconnectAsync().ConfigureAwait(false);
        Dispatcher.Invoke(() =>
        {
            HomeErrorText.Visibility = Visibility.Collapsed;
            StatusText.Text = "قطع است";
        });
    }

    // ----------------------------------------------------------------- servers UI
    /// <summary>
    /// Recommended card (Android server screen): the fastest FREE server,
    /// one tap to connect. Prefers a measured ping; falls back to the
    /// fastest free entry even if unmeasured (1.1.49 shows unmeasured
    /// servers instead of hiding them).
    /// </summary>
    private void UpdateRecommendedCard()
    {
        ServerDto? best = null;
        foreach (var s in _servers)
        {
            if (!s.Free || !s.Allowed) continue;
            if (best is null) { best = s; continue; }
            if (s.PingMs > 0 && (best.PingMs <= 0 || s.PingMs < best.PingMs)) best = s;
        }
        if (best is null)
        {
            RecommendedCard.Visibility = Visibility.Collapsed;
            _recommendedServerId = null;
            return;
        }
        _recommendedServerId = best.Id;
        RecommendedFlag.Text = best.Flag;
        RecommendedCountry.Text = best.CountryFa;
        RecommendedPing.Text = best.PingMs > 0 ? $"{best.PingMs}ms" : "—";
        RecommendedCard.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Empty state: never a silent zero. When the engine returns an
    /// empty list, say WHY (fetch failed vs ping found none vs still
    /// loading) and offer a retry button.
    /// </summary>
    private void UpdateEmptyState(ServersDto? res)
    {
        if (_servers.Count > 0)
        {
            EmptyState.Visibility = Visibility.Collapsed;
            return;
        }
        // 1.1.50: the empty state shows the ENGINE's actual state in
        // plain words — is it alive, which version answered, and the
        // last refresh outcome (fetched/published/error) — so the cause
        // is visible on screen without the log. A reboot ruled out a
        // stale engine, so the remaining suspects are: the engine not
        // starting, the refresh publishing zero, or the UI hiding what
        // the engine serves. This text tells which one it is.
        var engineLine = _engineVersion is null
            ? "موتور: پاسخ نمی‌دهد (روشن نیست یا کرش کرده)"
            : $"موتور: روشن است (نسخه {NormalizeVersion(_engineVersion)})";
        string detail;
        string refreshLine;
        if (res is null)
        {
            // 1.1.50: res is null when the engine did not answer at all —
            // still show the state (with retry) instead of a blank page.
            detail = AppStrings.Get("empty_engine_unreachable");
            refreshLine = "آخرین بروزرسانی: —";
        }
        else
        {
            detail = res.Refresh?.Error switch
            {
                "fetch_failed" => AppStrings.Get("empty_fetch_failed"),
                _ => res.Refreshing ? AppStrings.Get("empty_loading") : AppStrings.Get("empty_none"),
            };
            refreshLine = res.Refresh is null
                ? "آخرین بروزرسانی: —"
                : $"دریافت‌شده: {res.Refresh.Fetched} — منتشرشده: {res.Refresh.Published}"
                  + (string.IsNullOrEmpty(res.Refresh.Error) ? "" : $" — خطا: {res.Refresh.Error}");
        }
        EmptyStateText.Text = $"{engineLine}\n{refreshLine}\n{detail}";
        EmptyState.Visibility = Visibility.Visible;
    }

    private async void EmptyRetryButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshServersNowAsync();
    }

    private async Task RefreshServersNowAsync()
    {
        var _ = await _api.RefreshServersAsync();
        await RefreshServersAsync();
    }

    private void ServersList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ServersList.SelectedItem is not ServerDto s) return;
        VipNote.Visibility = Visibility.Collapsed;
        if (!s.Allowed)
        {
            VipNote.Visibility = Visibility.Visible;
            ServersList.SelectedItem = null;
            return;
        }
        _selectedServerId = s.Id;
        if (_status?.Connected == true)
        {
            // Switch server: connect to the new one; TryConnectAsync falls
            // back to the previous working server on failure.
            _ = TryConnectAsync(s.Id);
        }
        else
        {
            // One-tap connect (Android): a row tap connects immediately
            // instead of only selecting; Home shows the connect state.
            _ = TryConnectAsync(s.Id);
            SwitchTab("home");
        }
    }

    /// <summary>
    /// Country group header: one tap connects to that country's fastest
    /// server (Android country rows). The header's DataContext is the
    /// CollectionViewGroup.
    /// </summary>
    private async void CountryGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button b || b.DataContext is not CollectionViewGroup group) return;
        ServerDto? best = null;
        foreach (var item in group.Items)
        {
            if (item is not ServerDto s || !s.Allowed) continue;
            if (best is null || (s.PingMs > 0 && (best.PingMs <= 0 || s.PingMs < best.PingMs))) best = s;
        }
        if (best is null) return;
        _selectedServerId = best.Id;
        await TryConnectAsync(best.Id);
        SwitchTab("home");
    }

    /// <summary>Recommended card: one tap connects to the fastest free server.</summary>
    private async void RecommendedConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recommendedServerId is null) return;
        _selectedServerId = _recommendedServerId;
        await TryConnectAsync(_recommendedServerId);
        SwitchTab("home");
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchBox.Text == _searchPlaceholder) return;
        _search = SearchBox.Text;
        CollectionViewSource.GetDefaultView(_servers).Refresh();
    }

    private async void RefreshServersButton_Click(object sender, RoutedEventArgs e)
    {
        // Manual fast refresh (Android): the engine re-fetches + re-pings
        // in the background (<=5 s) while the cached list stays visible.
        await RefreshServersNowAsync();
        await Task.Delay(TimeSpan.FromSeconds(6));
        await RefreshServersAsync();
    }

    // ------------------------------------------------------------ Safe Mode
    private bool _safeModeLoading;
    private List<CountryGroupDto> _safeModeCountries = new();

    private async Task RefreshSafeModeAsync()
    {
        var st = await _api.GetSafeModeAsync().ConfigureAwait(false);
        if (st is null) return;
        Dispatcher.Invoke(() =>
        {
            _safeModeLoading = true;
            try
            {
                SafeModeToggle.IsChecked = st.Enabled;
                SafeModeCountryCombo.ItemsSource = _safeModeCountries;
                SafeModeCountryCombo.SelectedValue = st.Country ?? "";
                SafeModeLockedText.Visibility = st.Locked ? Visibility.Visible : Visibility.Collapsed;
                SafeModeCountryCombo.IsEnabled = st.Enabled && !st.Locked;
            }
            finally { _safeModeLoading = false; }
        });
    }

    private async void SafeModeToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_safeModeLoading) return;
        var enabled = SafeModeToggle.IsChecked == true;
        var country = (SafeModeCountryCombo.SelectedValue as string) ?? "";
        var st = await _api.SetSafeModeAsync(enabled, country).ConfigureAwait(false);
        Dispatcher.Invoke(() =>
        {
            if (st is null) return;
            _safeModeLoading = true;
            try
            {
                SafeModeToggle.IsChecked = st.Enabled;
                SafeModeCountryCombo.SelectedValue = st.Country ?? "";
                SafeModeLockedText.Visibility = st.Locked ? Visibility.Visible : Visibility.Collapsed;
                SafeModeCountryCombo.IsEnabled = st.Enabled && !st.Locked;
                SafeModeNote.Text = st.Locked
                    ? "حالت امن فقط برای مشترکین ویژه فعال می‌شود."
                    : st.Enabled
                        ? $"حالت امن روشن — اتصال فقط به {(string.IsNullOrEmpty(st.Country) ? "کشور انتخاب‌شده" : st.Country)}"
                        : "حالت امن خاموش است.";
            }
            finally { _safeModeLoading = false; }
        });
    }

    private async void SafeModeCountryCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_safeModeLoading) return;
        if (SafeModeToggle.IsChecked != true) return;
        var country = (SafeModeCountryCombo.SelectedValue as string) ?? "";
        if (string.IsNullOrEmpty(country)) return;
        await _api.SetSafeModeAsync(true, country).ConfigureAwait(false);
    }

    private async void GiftOpenButton_Click(object sender, RoutedEventArgs e)
    {
        GiftBox.Visibility = GiftBox.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (GiftBox.Visibility == Visibility.Visible) GiftCodeInput.Focus();
    }

    private async void GiftRedeemButton_Click(object sender, RoutedEventArgs e)
    {
        var code = GiftCodeInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(code)) return;
        var res = await _api.RedeemAsync(code).ConfigureAwait(false);
        Dispatcher.Invoke(async () =>
        {
            if (res.Ok)
            {
                GiftMsg.Text = "کد فعال شد ✅";
                GiftMsg.Visibility = Visibility.Visible;
                GiftError.Visibility = Visibility.Collapsed;
                await RefreshAccountTabAsync();
                await RefreshServersAsync();
            }
            else
            {
                GiftError.Text = string.IsNullOrWhiteSpace(res.Error) ? "کد نامعتبر است یا قبلاً استفاده شده." : res.Error;
                GiftError.Visibility = Visibility.Visible;
                GiftMsg.Visibility = Visibility.Collapsed;
            }
        });
    }

    // ------------------------------------------------------------ premium tab
    private async Task RefreshPlansAsync()
    {
        var res = await _api.GetPlansAsync().ConfigureAwait(false);
        if (res is null) return;
        Dispatcher.Invoke(() =>
        {
            PlansList.ItemsSource = res.Plans;
            PlansEmptyText.Visibility = res.Plans.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    private async Task RefreshAccountTabAsync()
    {
        var sub = await _api.GetSubscriptionAsync().ConfigureAwait(false);
        if (sub is null) return;
        // Device ID (Android 1.1.44 profile): per-install UUID, shown on
        // the Account tab with a copy button; sent with login/sub/redeem.
        var device = sub.SignedIn ? await _api.GetDeviceIdAsync().ConfigureAwait(false) : null;
        Dispatcher.Invoke(() =>
        {
            var signedIn = sub.SignedIn;
            AuthSignedInPanel.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
            AuthFormPanel.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
            if (signedIn) AuthEmailText.Text = sub.Email ?? "";
            if (signedIn) DeviceIdText.Text = device?.DeviceId ?? "—";
            DeviceCopiedText.Visibility = Visibility.Collapsed;
            AuthSubText.Text = sub.Subscriber
                ? $"اشتراک ویژه تا {sub.RemainingDays} روز دیگر فعال است."
                : sub.Gift ? "اشتراک هدیه فعال است." : "اشتراک فعالی ندارید.";
            SubStatusText.Text = sub.Subscriber
                ? $"شما مشترک ویژه هستید — {sub.RemainingDays} روز باقی مانده."
                : sub.Gift
                    ? "اشتراک هدیه فعال است."
                    : "شما مشترک نیستید. با خرید اشتراک، همه‌ی سرورها باز می‌شود و محدودیت ۳۰ دقیقه‌ای حذف می‌شود.";
            // 1.1.50: a user who already has a subscription never sees
            // the redeem box — showing "ثبت کد اشتراک" under "۲۹ روز
            // باقی مانده" only confuses. It is shown only with no active
            // subscription (subscriber with days left, or gift).
            var hasActiveSub = (sub.Subscriber && sub.RemainingDays > 0) || sub.Gift;
            RedeemSection.Visibility = hasActiveSub ? Visibility.Collapsed : Visibility.Visible;
            if (sub.VolumeLimited)
            {
                VolumeBlock.Visibility = Visibility.Visible;
                VolTotal.Text = sub.VolumeGb is not null ? $"{sub.VolumeGb:0.##} گیگابایت" : "—";
                VolUsed.Text = $"{sub.UsedGb:0.##} گیگابایت";
                VolRemaining.Text = sub.RemainingGb is not null ? $"{sub.RemainingGb:0.##} گیگابایت" : "—";
                VolFill.Value = sub.UsagePercent ?? 0;
                VolNote.Text = sub.VolumeExceeded ? "حجم شما تمام شده است." : "حجم شما به‌روز است.";
            }
            else
            {
                VolumeBlock.Visibility = Visibility.Collapsed;
            }
        });
    }

    private async void RedeemButton_Click(object sender, RoutedEventArgs e)
    {
        var code = RedeemCodeInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(code)) return;
        var res = await _api.RedeemAsync(code).ConfigureAwait(false);
        Dispatcher.Invoke(async () =>
        {
            if (res.Ok)
            {
                RedeemMsg.Text = "اشتراک فعال شد ✅ — همه‌ی سرورها باز شد.";
                RedeemMsg.Visibility = Visibility.Visible;
                RedeemError.Visibility = Visibility.Collapsed;
                // Unlock-all: the engine already forced a subscription
                // re-read; rebuild the account tab and the server locks.
                await RefreshAccountTabAsync();
                await RefreshServersAsync();
            }
            else
            {
                RedeemError.Text = string.IsNullOrWhiteSpace(res.Error) ? "کد نامعتبر است یا قبلاً استفاده شده." : res.Error;
                RedeemError.Visibility = Visibility.Visible;
                RedeemMsg.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void PlanBuyButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button b || b.Tag is not string url || string.IsNullOrWhiteSpace(url)) return;
        OpenUrl(url);
    }

    // ------------------------------------------------------------ account tab
    private async void LoginButton_Click(object sender, RoutedEventArgs e)
    {
        var email = AuthEmailInput.Text.Trim();
        var pass = AuthPasswordInput.Password;
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pass)) return;
        var res = await _api.LoginAsync(email, pass).ConfigureAwait(false);
        Dispatcher.Invoke(async () =>
        {
            if (res.Ok)
            {
                AuthOkText.Text = "ورود انجام شد ✅";
                AuthOkText.Visibility = Visibility.Visible;
                AuthErrorText.Visibility = Visibility.Collapsed;
                await RefreshAccountTabAsync();
            }
            else
            {
                AuthErrorText.Text = string.IsNullOrWhiteSpace(res.Error) ? "ورود انجام نشد؛ دوباره تلاش کنید." : res.Error;
                AuthErrorText.Visibility = Visibility.Visible;
            }
        });
    }

    private async void SignupButton_Click(object sender, RoutedEventArgs e)
    {
        var email = AuthEmailInput.Text.Trim();
        var pass = AuthPasswordInput.Password;
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pass)) return;
        var res = await _api.SignupAsync(email, pass).ConfigureAwait(false);
        Dispatcher.Invoke(async () =>
        {
            if (res.Ok)
            {
                AuthOkText.Text = "ثبت‌نام انجام شد ✅";
                AuthOkText.Visibility = Visibility.Visible;
                AuthErrorText.Visibility = Visibility.Collapsed;
                await RefreshAccountTabAsync();
            }
            else
            {
                AuthErrorText.Text = string.IsNullOrWhiteSpace(res.Error) ? "ثبت‌نام انجام نشد؛ دوباره تلاش کنید." : res.Error;
                AuthErrorText.Visibility = Visibility.Visible;
            }
        });
    }

    private async void ForgotButton_Click(object sender, RoutedEventArgs e)
    {
        var email = AuthEmailInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(email))
        {
            AuthErrorText.Text = "اول ایمیل خود را وارد کنید.";
            AuthErrorText.Visibility = Visibility.Visible;
            return;
        }
        var res = await _api.RecoverAsync(email).ConfigureAwait(false);
        Dispatcher.Invoke(() =>
        {
            if (res.Ok)
            {
                AuthOkText.Text = "اگر ایمیل وجود داشته باشد، پیام بازیابی ارسال شد.";
                AuthOkText.Visibility = Visibility.Visible;
                AuthErrorText.Visibility = Visibility.Collapsed;
            }
            else
            {
                AuthErrorText.Text = "ارسال پیام بازیابی انجام نشد.";
                AuthErrorText.Visibility = Visibility.Visible;
            }
        });
    }

    private async void LogoutButton_Click(object sender, RoutedEventArgs e)
    {
        await _api.LogoutAsync().ConfigureAwait(false);
        await RefreshAccountTabAsync().ConfigureAwait(false);
    }

    private async Task LoadProfileLinksAsync()
    {
        var links = await _api.GetProfileLinksAsync().ConfigureAwait(false);
        var items = new List<ProfileLinkDto>();
        foreach (var l in links)
        {
            if (l.ComingSoon || string.IsNullOrWhiteSpace(l.Url)) continue;
            items.Add(l);
        }
        items.Add(new ProfileLinkDto { LabelFa = "وب‌سایت", Url = "https://vpn5g.surge.sh" });
        items.Add(new ProfileLinkDto { LabelFa = "ربات تلگرام", Url = "https://t.me/VPN5G_IRBot" });
        items.Add(new ProfileLinkDto { LabelFa = "کانال", Url = "https://t.me/VPNCRACKNET" });
        Dispatcher.Invoke(() => ProfileLinksList.ItemsSource = items);
    }

    private void ProfileLinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button b || b.Tag is not string url) return;
        OpenUrl(url);
    }

    // ---------------------------------------------------------------- update
    private async Task UpdateBannerTickAsync(bool force)
    {
        if (_dismissedUpdate || _updateInstalling) return;
        var snap = await _api.CheckUpdateAsync(force).ConfigureAwait(false);
        if (snap is null) return;
        Dispatcher.Invoke(() =>
        {
            UpdateSettingsText.Text = snap.UpdateAvailable
                ? AppStrings.Get("update_new", snap.LatestVersion ?? "")
                : AppStrings.Get("update_latest", AppVersion);
            if (snap.UpdateAvailable)
            {
                UpdateBanner.Visibility = Visibility.Visible;
                UpdateVersionText.Text = snap.LatestVersion ?? "";
            }
        });
    }

    private async Task UpdateStatusTickAsync()
    {
        if (!_updateInstalling) return;
        var snap = await _api.GetUpdateStatusAsync().ConfigureAwait(false);
        if (snap is null) return;
        Dispatcher.Invoke(() =>
        {
            if (snap.State == "downloaded")
            {
                UpdateProgressPanel.Visibility = Visibility.Collapsed;
                UpdateProgressText.Text = "";
                UpdateButton.Content = "نصب بروزرسانی";
                UpdateButton.IsEnabled = true;
                _updateInstalling = false;
                return;
            }
            if (snap.State == "failed")
            {
                UpdateErrorText.Text = snap.Error ?? "بروزرسانی ناموفق بود.";
                UpdateErrorText.Visibility = Visibility.Visible;
                UpdateButton.IsEnabled = true;
                _updateInstalling = false;
                return;
            }
            if (snap.State == "downloading" && snap.Total > 0)
            {
                UpdateProgressPanel.Visibility = Visibility.Visible;
                var pct = (int)(snap.Downloaded * 100 / snap.Total);
                UpdateProgressBar.Value = pct;
                UpdateProgressText.Text = $"{pct}٪ — {(snap.Downloaded / 1024 / 1024):0.0} از {(snap.Total / 1024 / 1024):0.0} مگابایت";
            }
        });
    }

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        var state = (await _api.GetUpdateStatusAsync().ConfigureAwait(false))?.State;
        if (state == "downloaded")
        {
            var (ok, err) = await _api.UpdateApplyAsync().ConfigureAwait(false);
            if (ok)
            {
                // The updater replaces Vpn5gWpf.exe; close so it can extract.
                _ = Task.Delay(1000).ContinueWith(_ => Dispatcher.Invoke(() => BeginQuit()));
            }
            else
            {
                Dispatcher.Invoke(() =>
                {
                    UpdateErrorText.Text = err ?? "نصب بروزرسانی ناموفق بود.";
                    UpdateErrorText.Visibility = Visibility.Visible;
                });
            }
            return;
        }
        _updateInstalling = true;
        UpdateButton.IsEnabled = false;
        UpdateProgressPanel.Visibility = Visibility.Visible;
        UpdateProgressText.Text = "در حال دانلود…";
        var (dlOk, dlErr) = await _api.UpdateDownloadAsync().ConfigureAwait(false);
        if (!dlOk)
        {
            _updateInstalling = false;
            Dispatcher.Invoke(() =>
            {
                UpdateErrorText.Text = dlErr ?? "دانلود بروزرسانی ناموفق بود.";
                UpdateErrorText.Visibility = Visibility.Visible;
                UpdateButton.IsEnabled = true;
            });
            return;
        }
        _updateStatusTimer.Start();
    }

    private void UpdateDismissButton_Click(object sender, RoutedEventArgs e)
    {
        _dismissedUpdate = true;
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------- announcement
    private async Task LoadAnnouncementAsync()
    {
        var ann = await _api.GetAnnouncementAsync().ConfigureAwait(false);
        if (ann is null || string.IsNullOrWhiteSpace(ann.Text)) return;
        var seq = ++_announcementSeq;
        Dispatcher.Invoke(() =>
        {
            if (seq != _announcementSeq) return;
            AnnouncementText.Text = ann.Text;
            AnnouncementText.Tag = ann.LinkUrl;
            AnnouncementBar.Visibility = Visibility.Visible;
        });
    }

    private void AnnouncementText_Click(object sender, RoutedEventArgs e)
    {
        if (AnnouncementText.Tag is string url && !string.IsNullOrWhiteSpace(url))
            OpenUrl(url);
    }

    private void AnnouncementCloseButton_Click(object sender, RoutedEventArgs e)
    {
        AnnouncementBar.Visibility = Visibility.Collapsed;
        _announcementSeq++;
    }

    // ---------------------------------------------------------------- settings
    private void AutoStartToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton t) return;
        _autoStart = t.IsChecked == true;
        WriteAutoStart(_autoStart);
    }

    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        _dismissedUpdate = false;
        UpdateBanner.Visibility = Visibility.Collapsed;
        await UpdateBannerTickAsync(force: true);
        UpdateSettingsText.Text = UpdateBanner.Visibility == Visibility.Visible
            ? UpdateSettingsText.Text
            : AppStrings.Get("update_latest", AppVersion);
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", ExeDir()) { UseShellExecute = true });
        }
        catch
        {
            // Explorer unavailable: ignore.
        }
    }

    private void OpenUrlButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button b || b.Tag is not string url) return;
        OpenUrl(url);
    }

    private void OpenBotButton_Click(object sender, RoutedEventArgs e)
        => OpenUrl("https://t.me/VPN5G_IRBot");

    private void EngineRetryButton_Click(object sender, RoutedEventArgs e)
    {
        EngineErrorBar.Visibility = Visibility.Collapsed;
        _ = StartEngineAsync();
    }

    /// <summary>
    /// Bell (Android announcements affordance): show the latest
    /// announcement, or say there is none.
    /// </summary>
    private async void BellButton_Click(object sender, RoutedEventArgs e)
    {
        var ann = await _api.GetAnnouncementAsync().ConfigureAwait(false);
        Dispatcher.Invoke(() =>
        {
            if (ann is null || string.IsNullOrWhiteSpace(ann.Text))
            {
                StatusBarText.Text = AppStrings.Get("no_announcement");
                return;
            }
            AnnouncementText.Text = ann.Text;
            AnnouncementText.Tag = ann.LinkUrl;
            AnnouncementBar.Visibility = Visibility.Visible;
        });
    }

    /// <summary>
    /// Device ID copy button (Android profile): copies this install's
    /// device UUID to the clipboard.
    /// </summary>
    private void DeviceCopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(DeviceIdText.Text)) return;
        System.Windows.Clipboard.SetText(DeviceIdText.Text);
        DeviceCopiedText.Visibility = Visibility.Visible;
    }

    // ------------------------------------------------------------------ tray
    private void ShowWindowFromTray()
    {
        Dispatcher.Invoke(() =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        });
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_quitting) return;
        // Close = quit (the window is the app). Cancel the first close,
        // tell the engine to quit, then close for real after a short delay.
        e.Cancel = true;
        BeginQuit();
    }

    private void BeginQuit()
    {
        if (_quitting) return;
        _quitting = true;
        Hide();
        _ = Task.Run(async () =>
        {
            // 1.1.51: ALWAYS ask the engine to quit — in 1.1.50 this was
            // skipped when the engine was adopted (_engineOwned == false),
            // so closing the window left an orphaned vpn5g.exe running
            // with no window and no tray icon: invisible in Task Manager's
            // Apps list, holding the port, and blocking the next launch
            // (the new engine exits at once on the single-instance guard).
            // An adopted engine belongs to this UI and nothing else.
            try { await _api.QuitAsync().ConfigureAwait(false); } catch { }
            try { await Task.Delay(800).ConfigureAwait(false); } catch { }
            // Fallback: if the port still answers, kill by name so no
            // orphan survives a failed /api/quit.
            try
            {
                if (await _api.GetConfigAsync().ConfigureAwait(false) is not null)
                {
                    foreach (var p in Process.GetProcessesByName("vpn5g"))
                    {
                        try { p.Kill(); } catch { }
                        p.Dispose();
                    }
                }
            }
            catch { }
            Dispatcher.Invoke(() => Close());
        });
    }

    // ----------------------------------------------------------- entrance anim
    // 1.1.51: slide-only, NO opacity animation. In 1.1.50 this set
    // BottomNav.Opacity = 0 and held it at 1 only with a HoldEnd clock —
    // the base value stayed 0, so a dropped clock made the whole bottom
    // nav vanish (the empty grey bar Aref saw) until a tab tap happened
    // to re-animate a panel. A transform can never hide the nav.
    private void AnimateEntrance()
    {
        // Staggered rise (400 ms, 100 ms apart), matching the
        // Android motion spec (tween 400 ms + 100 ms delay per element).
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var children = new FrameworkElement[] { BottomNav, VersionText };
        var index = 0;
        foreach (var el in children)
        {
            var translate = new TranslateTransform { Y = 12 };
            el.RenderTransform = translate;
            el.Opacity = 1;
            el.BeginAnimation(OpacityProperty, null);
            var delay = index * 100;
            var yAnim = new System.Windows.Media.Animation.DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(400))
            {
                BeginTime = TimeSpan.FromMilliseconds(delay),
                EasingFunction = ease,
            };
            translate.BeginAnimation(TranslateTransform.YProperty, yAnim);
            index++;
        }
    }

    // ------------------------------------------------------------------ utils
    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // No browser registered / bad URL: ignore.
        }
    }
}
