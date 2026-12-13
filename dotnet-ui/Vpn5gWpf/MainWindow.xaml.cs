using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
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
    private readonly SemaphoreSlim _uiStatusLock = new(1, 1);
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _updateCheckTimer;
    private readonly DispatcherTimer _updateStatusTimer;

    private bool _engineReady;
    private bool _quitting;
    private bool _quitCompleted;
    private bool _diagnosticsUploaded;
    private bool _diagnosticsUploadInFlight;
    private bool _earlyDiagnosticsDone;
    private bool _bundledLoaded;
    private DateTime _lastEngineRetryUtc = DateTime.MinValue;
    private bool _engineStartInFlight;
    private readonly object _engineStartLock = new();
    private string? _engineVersion;

    private StatusDto? _status;
    private readonly RangeObservableCollection<ServerDto> _servers = new();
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
    /// The real app version, from the assembly (csproj Version 1.1.53)
    /// — never a hardcoded string. The 1.1.47 literals here used to tell
    /// Aref he had 1.1.47 and "the newest version", so the updater never
    /// prompted him.
    /// </summary>
    private static string AppVersion
    {
        get
        {
            var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? "1.1.56" : $"{v.Major}.{v.Minor}.{v.Build}";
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
        // 1.1.56: NO grouping. Grouped virtualization (even with
        // IsVirtualizingWhenGrouping) left the servers tab blank on
        // Aref's PC in 1.1.55 while the collection held 300 rows —
        // containers were never realized for the collapsed-then-shown
        // panel. A flat sorted/filtered list virtualizes reliably;
        // each row already shows flag + country.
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
            // 1.1.53: the bundled snapshot is shown FIRST, before any
            // engine contact — the list is never empty on first launch,
            // even when the engine is down (Eon-style baked-in list).
            await LoadBundledServersAsync();
            // 1.1.51: the poll timer starts BEFORE the engine — in 1.1.50
            // a failed engine start threw inside StartEngineAsync and
            // killed this whole handler, so the timer never started and
            // no server ever loaded until the app was reopened. The timer
            // also retries the engine (PollOnceAsync) while it is down.
            _pollTimer.Start();
            _updateCheckTimer.Start();
            // 1.1.53: the engine is owned by the watchdog now, not by
            // this window — fire-and-forget, never awaited here. The old
            // awaited StartEngineAsync could sit in the stale-engine
            // replace/kill loops for ~8 minutes (each GetConfigAsync
            // takes up to 8 s) while the status bar said
            // «در حال آماده‌سازی…» and the poll loop was neutered by
            // the _engineStartInFlight guard. That is the "app hangs on
            // launch" report. The wait below is bounded and off-thread.
            _ = StartEngineAsync();
            // 1.1.53: early diagnostics — if the engine still has not
            // answered 15 s after launch, save + upload the row NOW.
            // In 1.1.52 the row was only written after the start
            // sequence finished, so killing the app mid-start (the
            // minutes-long R2 case) left zero rows from the real PC.
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                if (_quitting || _earlyDiagnosticsDone) return;
                var visible = -1;
                try { Dispatcher.Invoke(() => visible = VisibleServerCount()); } catch { }
                if (visible <= 0)
                {
                    _earlyDiagnosticsDone = true;
                    await UploadDiagnosticsAsync("no_visible_servers").ConfigureAwait(false);
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                if (_quitting || _engineReady || _earlyDiagnosticsDone) return;
                _earlyDiagnosticsDone = true;
                await UploadDiagnosticsAsync("engine_unreachable").ConfigureAwait(false);
            });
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
            WriteUiStatus("loaded");
            if (Environment.GetEnvironmentVariable("VPN5G_UI_SELFTEST") == "1")
                _ = RunUiSelfTestAsync();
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
    private bool _showAllServers;
    private readonly HashSet<string> _sanctionedCodes = new(StringComparer.OrdinalIgnoreCase);

    private bool FilterServer(object item)
    {
        if (item is not ServerDto s) return false;
        if (_showAllServers) return true;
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
        _showAllServers = false;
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
            Dispatcher.Invoke(() => AddServersBulk(list));
        }
        catch (Exception ex)
        {
            // Corrupt cache: ignore; the bundled list + engine fetch
            // repopulate. Logged, never silent (1.1.54).
            WriteEngineLog($"server cache load failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 1.1.54: bulk insert for the server list — ONE Reset notification
    /// for the whole batch, and the grouped/sorted/filtered view's
    /// descriptions are NEVER mutated. History: per-row Add re-sorted
    /// and re-grouped on every row (freeze); DeferRefresh threw on the
    /// grouped view (CI 48979397029); lifting sort/group/filter for the
    /// batch (1.1.53) still left the list empty on the real PC and in
    /// CI diagnostics (servers_count=1 in every 1.1.53 CI row) — the
    /// failure was swallowed by a catch-all, so nobody saw it. Now:
    /// merges mutate existing rows in place, new rows go into the
    /// underlying list silently, one Reset makes the view do a single
    /// sort/group/filter pass, and any failure is LOGGED, never silent.
    /// </summary>
    private void AddServersBulk(IEnumerable<ServerDto> list)
    {
        var fresh = new List<ServerDto>();
        foreach (var s in list)
        {
            if (TryMergeServer(s)) continue;
            fresh.Add(s);
            if (!string.IsNullOrEmpty(s.Id)) _serverById[s.Id] = s;
            if (!string.IsNullOrEmpty(s.Uri)) _serverByUri[s.Uri] = s;
        }
        if (fresh.Count > 0) _servers.AddRange(fresh);
        // Merged rows changed Free/Allowed/GroupKey in place; the view
        // is not live-grouping/live-filtering, so one Refresh re-applies
        // section filter + grouping to the merged state.
        try { CollectionViewSource.GetDefaultView(_servers).Refresh(); }
        catch (Exception ex) { WriteEngineLog($"server view refresh failed: {ex.GetType().Name}: {ex.Message}"); }
        EnsureServersVisible();
    }

    /// <summary>
    /// 1.1.54 fail-visible guarantee: if rows exist but the view shows
    /// none (section filter, search text, or a broken view), the list
    /// must still show servers — never a silent empty page. First drop
    /// the section/search filter; if the view still shows nothing,
    /// detach it and bind the raw collection.
    /// </summary>
    private void EnsureServersVisible()
    {
        if (_servers.Count == 0) return;
        var view = CollectionViewSource.GetDefaultView(_servers);
        int visible;
        try { visible = view.Cast<object>().Count(); } catch { visible = -1; }
        if (visible > 0) return;
        WriteEngineLog($"servers hidden by view (total={_servers.Count}, visible={visible}, section={_serverSection}) — forcing visible");
        _showAllServers = true;
        try { view.Refresh(); visible = view.Cast<object>().Count(); } catch { visible = -1; }
        if (visible > 0) return;
        // Last resort: no view at all. A plain list of every server
        // beats an empty page every time.
        ServersList.ItemsSource = _servers;
        WriteEngineLog("server view detached — showing raw collection");
    }

    private int VisibleServerCount()
    {
        try
        {
            if (ReferenceEquals(ServersList.ItemsSource, _servers)) return _servers.Count;
            return CollectionViewSource.GetDefaultView(_servers).Cast<object>().Count();
        }
        catch { return -1; }
    }

    /// <summary>Observable UI state for CI gates + support (1.1.54).</summary>
    private void WriteUiStatus(string where)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LocalAppFolder);
            Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(new
            {
                where,
                version = AppVersion,
                tab = _currentTab,
                section = _serverSection,
                servers = _servers.Count,
                visible = VisibleServerCount(),
                navVisible = BottomNav.Visibility == Visibility.Visible && BottomNav.Opacity > 0.99,
                windows = System.Windows.Application.Current?.Windows.Cast<System.Windows.Window>().Count(w => w is not LanguagePickerWindow) ?? -1,
                adOverlay = AdOverlay.Visibility == Visibility.Visible,
                realized = ServersList.ItemContainerGenerator.Status == System.Windows.Controls.Primitives.GeneratorStatus.ContainersGenerated ? ServersList.Items.Count : 0,
                at = DateTime.UtcNow.ToString("o"),
            });
            _ = Task.Run(async () =>
            {
                await _uiStatusLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    File.WriteAllText(Path.Combine(dir, "ui-status.json"), json);
                    File.AppendAllText(Path.Combine(dir, "ui-status.log.jsonl"), json + "\n");
                }
                catch { }
                finally { _uiStatusLock.Release(); }
            });
        }
        catch { }
    }

    /// <summary>
    /// 1.1.53: the bundled server snapshot, embedded in the UI
    /// (Vpn5gWpf.csproj: bundled-servers.json, same file the engine
    /// embeds in store.go). Shown immediately at startup, BEFORE any
    /// engine contact — the list is never empty on first launch, even
    /// when the engine is down (Eon-style baked-in list). Entries carry
    /// only protocol/country/name/uri; they merge with the live list
    /// via UpsertServer (keyed by Uri when Id is empty), so the engine
    /// fills in real flags, pings and free/allowed flags when it
    /// answers. Bundled rows are marked Free + Allowed so they show in
    /// the free tab and are tappable; the engine enforces the real
    /// free-20 / subscriber rules on merge.
    /// </summary>
    private async Task LoadBundledServersAsync()
    {
        if (_bundledLoaded) return;
        _bundledLoaded = true;
        try
        {
            using var stream = System.Reflection.Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("bundled-servers.json");
            if (stream is null)
            {
                WriteEngineLog("bundled-servers.json resource MISSING from the UI assembly");
                return;
            }
            using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
            var list = new List<ServerDto>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String)
                {
                    var uri = el.GetString();
                    if (!string.IsNullOrWhiteSpace(uri))
                        list.Add(new ServerDto { Uri = uri, Free = true, Allowed = true });
                    continue;
                }
                if (el.ValueKind != JsonValueKind.Object) continue;
                var uri2 = el.TryGetProperty("uri", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                if (string.IsNullOrWhiteSpace(uri2)) continue;
                var country = el.TryGetProperty("country", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                list.Add(new ServerDto
                {
                    Uri = uri2,
                    Protocol = el.TryGetProperty("protocol", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null,
                    Country = country,
                    CountryFa = country,
                    Name = el.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null,
                    Free = true,
                    Allowed = true,
                });
            }
            if (list.Count == 0)
            {
                WriteEngineLog("bundled server list parsed to ZERO entries");
                return;
            }
            Dispatcher.Invoke(() =>
            {
                AddServersBulk(list);
                _serversLoaded = true;
                ServersCountText.Text = $"{VisibleServerCount()} سرور (لیست داخلی) — در حال بروزرسانی…";
                UpdateEmptyState(null);
                WriteUiStatus("bundled");
            });
            // 1.1.54: observable proof AFTER the insert — parsed count,
            // collection count and VISIBLE count. The 1.1.53 gate only
            // checked the parsed count written before the insert, so it
            // passed while the list itself stayed empty (CI diagnostics
            // servers_count=1, and no servers on Aref's PC).
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TAHA VPN 5G");
                Directory.CreateDirectory(dir);
                int ui = 0, visible = -1;
                Dispatcher.Invoke(() => { ui = _servers.Count; visible = VisibleServerCount(); });
                File.WriteAllText(Path.Combine(dir, "bundled-list.json"),
                    JsonSerializer.Serialize(new { count = list.Count, uiCount = ui, visibleCount = visible, loadedAt = DateTime.UtcNow.ToString("o"), version = AppVersion }));
                WriteEngineLog($"bundled list loaded: parsed={list.Count} ui={ui} visible={visible}");
            }
            catch (Exception ex) { WriteEngineLog($"bundled status write failed: {ex.GetType().Name}: {ex.Message}"); }
        }
        catch (Exception ex)
        {
            // 1.1.54: NEVER swallow this silently again — a silent catch
            // here is why three releases shipped an empty list with no
            // evidence. Log it where diagnostics can see it.
            WriteEngineLog($"bundled list load FAILED: {ex.GetType().Name}: {ex.Message}");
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

    // ------------------------------------------------------------ engine start
    // 1.1.53: the UI no longer starts, kills, or replaces the engine.
    // That job belongs to vpn5g-watchdog.exe (cmd/watchdog), a
    // user-session supervisor detached from this window: it survives the
    // UI closing or crashing, owns vpn5g.exe, health-checks it every 5 s
    // with a 2 s probe, and restarts it on crash/hang. The 1.1.52 code
    // below used to do the same work inline — ReplaceStaleEngineAsync
    // (30 x GetConfigAsync at an 8 s timeout = up to ~255 s) +
    // KillNonAnsweringEngineAsync + two 30 s StartBundledEngineAndWait
    // attempts — so the Loaded handler could sit in StartEngineAsync
    // for ~8 minutes showing only «در حال آماده‌سازی…» while the poll
    // loop was neutered by the _engineStartInFlight guard. That is the
    // "app hangs on launch, no servers, no diagnostics row" report:
    // the diagnostics upload only ran AFTER that sequence finished, so
    // killing the app mid-start left zero rows from the real PC.
    //
    // The UI now only (1) makes sure the watchdog is running (start it
    // detached if it is not — never wait on it) and (2) polls the
    // engine API with a 2 s probe until it answers, bounded to 60 s.
    // The bundled server list is already on screen by then
    // (LoadBundledServersAsync), so the user never stares at an empty
    // list while the engine comes up. The poll loop keeps retrying
    // afterwards, exactly as in 1.1.51.
    private static string WatchdogExePath => Path.Combine(ExeDir(), "vpn5g-watchdog.exe");

    /// <summary>
    /// Start the watchdog detached if it is not already running. The
    /// watchdog owns its own named mutex ("TAHA VPN 5G Watchdog"): if
    /// another copy is alive, our start exits at once and we just adopt
    // the engine it supervises. Fire-and-forget by design — the UI must
    /// never wait on a child process. In portable mode (no install, no
    /// Run key) this is what starts supervision; in installed mode the
    /// Run key already started it at login.
    /// </summary>
    private void StartWatchdogIfNeeded()
    {
        try
        {
            // 1.1.56: a watchdog from ANOTHER folder (old install, e.g.
            // the D:\TAHA VPN 5G leftovers) holds the named mutex and
            // supervises a deleted/old engine — our watchdog then exits
            // on the mutex and the local port never answers (1.1.55
            // video: connect countdown fails, engine port dead). Reclaim:
            // kill watchdog/engine processes that are not from THIS
            // install folder, then start ours.
            var ourDir = ExeDir().TrimEnd('\\');
            var oursRunning = false;
            foreach (var name in new[] { "vpn5g-watchdog", "vpn5g" })
            {
                foreach (var proc in Process.GetProcessesByName(name))
                {
                    try
                    {
                        var path = proc.MainModule?.FileName ?? "";
                        var dir = Path.GetDirectoryName(path)?.TrimEnd('\\') ?? "";
                        if (string.Equals(dir, ourDir, StringComparison.OrdinalIgnoreCase))
                        {
                            if (name == "vpn5g-watchdog") oursRunning = true;
                        }
                        else
                        {
                            WriteEngineLog($"killing foreign {name} pid {proc.Id} from {path}");
                            proc.Kill();
                            proc.WaitForExit(3000);
                        }
                    }
                    catch (Exception ex) { WriteEngineLog($"foreign {name} reclaim failed: {ex.GetType().Name}: {ex.Message}"); }
                    finally { proc.Dispose(); }
                }
            }
            if (oursRunning) return;
            var exe = WatchdogExePath;
            if (!File.Exists(exe))
            {
                WriteEngineLog("watchdog missing next to the UI — running without supervision (portable fallback)");
                return;
            }
            var start = new ProcessStartInfo(exe)
            {
                WorkingDirectory = ExeDir(),
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            var p = Process.Start(start);
            WriteEngineLog($"watchdog started (pid {p?.Id})");
            p?.Dispose();
        }
        catch (Exception ex)
        {
            WriteEngineLog($"watchdog start failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 1.1.51: single-flight guard for the engine wait. Two concurrent
    /// waits are harmless here (both only poll), but the guard keeps the
    /// 10 s poll retry from ever overlapping a wait that is still
    /// running, and it keeps the retry cadence honest.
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
        // This whole body runs on thread-pool threads (every await uses
        // ConfigureAwait(false)). Every UI touch goes through the
        // dispatcher (ShowEngineError / SetEngineState); nothing here is
        // allowed to fault the caller.
        try
        {
            SetEngineState("در حال آماده‌سازی…");
            OpenEngineLog();
            StartWatchdogIfNeeded();

            // Fast path: the watchdog (or a previous session) already has
            // an engine of our version answering.
            var config = await _api.GetConfigFastAsync().ConfigureAwait(false);
            if (config is not null && EngineVersionMatches(config.Version))
            {
                _engineReady = true;
                _engineVersion = config.Version;
                await RefreshServersAsync().ConfigureAwait(false);
                await RefreshPlansAsync().ConfigureAwait(false);
                await RefreshSafeModeAsync().ConfigureAwait(false);
                ScheduleEmptyListDiagnosticsCheck();
                return;
            }
            if (config is not null)
            {
                // A stale engine answers — the watchdog replaces it; the
                // UI only waits, it never kills anything itself anymore.
                WriteEngineLog($"stale engine answering (version {config.Version ?? "?"}) — expected v{AppVersion}; watchdog replaces it");
            }

            // Bounded wait for the watchdog to bring the engine up:
            // 60 s of 2 s probes. The old code waited up to ~8 minutes
            // here (8 s probes in the replace/kill loops); a hung
            // engine must never hold the UI hostage that long. After
            // this returns the poll loop retries every 10 s, and the
            // 15 s early-diagnostics timer has already saved a row if
            // the user kills the app in the meantime.
            var deadline = DateTime.UtcNow.AddSeconds(60);
            var lastWatchdogCheck = DateTime.UtcNow;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500).ConfigureAwait(false);
                // 1.1.56: if the watchdog died/was foreign during the
                // wait, restart supervision instead of waiting blind.
                if (DateTime.UtcNow - lastWatchdogCheck >= TimeSpan.FromSeconds(5))
                {
                    lastWatchdogCheck = DateTime.UtcNow;
                    StartWatchdogIfNeeded();
                }
                config = await _api.GetConfigFastAsync().ConfigureAwait(false);
                if (config is not null && EngineVersionMatches(config.Version))
                {
                    _engineReady = true;
                    _engineVersion = config.Version;
                    await RefreshServersAsync().ConfigureAwait(false);
                    await RefreshPlansAsync().ConfigureAwait(false);
                    await RefreshSafeModeAsync().ConfigureAwait(false);
                    ScheduleEmptyListDiagnosticsCheck();
                    return;
                }
            }
            WriteEngineLog("engine not ready after 60 s wait — the watchdog keeps retrying; uploading diagnostics");
            await UploadDiagnosticsAsync("engine_unreachable").ConfigureAwait(false);
            ShowEngineError("موتور پاسخ نمی‌دهد — لیست داخلی نمایش داده شده است.");
        }
        catch (Exception ex)
        {
            // Never let the startup sequence die quietly: log it, upload
            // diagnostics, show the error bar — and leave _engineReady
            // false so the poll loop retries the engine every 10 s.
            WriteEngineLog($"engine wait failed: {ex.GetType().Name}: {ex.Message}");
            await UploadDiagnosticsAsync("engine_unreachable").ConfigureAwait(false);
            ShowEngineError("موتور پاسخ نمی‌دهد — لیست داخلی نمایش داده شده است.");
        }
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
            // 1.1.53: FileShare.ReadWrite — the watchdog (cmd/watchdog)
            // appends the engine's stdout/stderr to this same file, and
            // the UI's own log lines go here too. With FileShare.Read
            // the first opener denied the other one a write handle.
            _engineLogWriter = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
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
            WriteEngineLog($"diagnostics state: reason={reason} servers={_servers.Count} tab={_currentTab} section={_serverSection}");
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
        // 1.1.53: instant switch, no storyboard. The slide mutated shared
        // transform state on every tap while the 1 s poller reset the same
        // panels (RestoreVisiblePanels) — during/after a UI freeze the
        // queued taps left panels mid-animation, which read as "menus hide
        // on tap". A tab switch must be a plain visibility change.
        shown.BeginAnimation(OpacityProperty, null);
        shown.Opacity = 1;
        shown.Visibility = Visibility.Visible;
        // 1.1.54: the bottom nav can NEVER hide — force visibility,
        // opacity and an identity transform on every tab switch.
        BottomNav.BeginAnimation(OpacityProperty, null);
        BottomNav.Opacity = 1;
        BottomNav.Visibility = Visibility.Visible;
        BottomNav.RenderTransform = new TranslateTransform(0, 0);
        // 1.1.56: nav buttons themselves vanished intermittently on
        // Aref's PC (خانه/سرورها) — force every button visible/opaque
        // and force a layout pass so a collapsed-then-shown panel and
        // the nav actually paint on this tap, not a later one.
        foreach (var b in new[] { HomeNavButton, ServersNavButton, PremiumNavButton, AccountNavButton, SettingsNavButton })
        {
            b.BeginAnimation(OpacityProperty, null);
            b.Opacity = 1;
            b.Visibility = Visibility.Visible;
        }
        shown.InvalidateMeasure();
        shown.InvalidateArrange();
        BottomNav.InvalidateMeasure();
        BottomNav.InvalidateArrange();
        UpdateLayout();
        WriteUiStatus("tab:" + tab);
        if (tab == "premium" || tab == "account") _ = RefreshAccountTabAsync();
        if (tab == "premium") _ = RefreshPlansAsync();
        if (tab == "servers")
        {
            EnsureServersVisible();
            if (ServersList.Items.Count > 0)
            {
                ServersList.ScrollIntoView(ServersList.Items[0]);
                ServersList.UpdateLayout();
            }
            // 1.1.50: navigation is decoupled from the refresh — the tab
            // is already visible above; the refresh is posted to the
            // dispatcher queue so nothing in it can delay the paint.
            // And the page is never blank while loading: show the state
            // immediately when the list is still empty.
            if (VisibleServerCount() <= 0)
            {
                EmptyState.Visibility = Visibility.Visible;
                EmptyStateText.Text = AppStrings.Get("empty_loading");
            }
            Dispatcher.BeginInvoke(new Action(() => _ = RefreshServersAsync()),
                System.Windows.Threading.DispatcherPriority.Background);
        }
        if (tab == "home") _ = LoadAnnouncementAsync();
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
                    Dispatcher.BeginInvoke(() =>
                    {
                        _engineVersion = null;
                        EngineErrorText.Text = "موتور برنامه پاسخ نمی‌دهد (پورت محلی 17890)؛ در حال تلاش دوباره…";
                        EngineErrorBar.Visibility = Visibility.Visible;
                        StatusBarText.Text = "ارتباط با موتور قطع شد.";
                    });
                }
                return;
            }
            _pollFailures = 0;
            _status = status;
            Dispatcher.BeginInvoke(() =>
            {
                _engineVersion = status.Version;
                EngineErrorBar.Visibility = Visibility.Collapsed;
                RenderStatus(status);
                ProcessInfoText.Text = $"پردازش‌ها در Task Manager: Vpn5gWpf.exe (رابط کاربری، PID {Environment.ProcessId}) و vpn5g.exe (موتور، زیر نظر vpn5g-watchdog.exe) — نسخهٔ موتور: {status.Version ?? "؟"}";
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
                // 1.1.53: bulk insert (AddServersBulk) — the per-row loop
                // used to re-sort/re-group the view on every Add.
                AddServersBulk(res.Servers ?? new List<ServerDto>());
                _sanctionedCodes.Clear();
                foreach (var g in res.GroupsSanctioned ?? new List<CountryGroupDto>())
                    if (!string.IsNullOrEmpty(g.Code)) _sanctionedCodes.Add(g.Code);
                if (res.Groups is { Count: > 0 })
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
    /// (fresh ping / free / allowed overwrite in place via INPC).
    /// Returns true when merged; false when the caller must add it as a
    /// new row (AddServersBulk batches those into one Reset).
    /// </summary>
    private bool TryMergeServer(ServerDto fresh)
    {
        ServerDto? existing = null;
        if (!string.IsNullOrEmpty(fresh.Id) && _serverById.TryGetValue(fresh.Id, out var byId))
            existing = byId;
        else if (!string.IsNullOrEmpty(fresh.Uri) && _serverByUri.TryGetValue(fresh.Uri, out var byUri))
            existing = byUri;
        if (existing is null) return false;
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
        if (string.IsNullOrEmpty(existing.Id) && !string.IsNullOrEmpty(fresh.Id))
        {
            existing.Id = fresh.Id;
            _serverById[fresh.Id] = existing;
        }
        return true;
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
        ShowAdOverlay(ad, durationSeconds,
            onCompleted: async () =>
            {
                _adDialogOpen = false;
                if (ad.Id is not null) await _api.StartupAdViewedAsync(ad.Id).ConfigureAwait(false);
            },
            onCancelled: () => { _adDialogOpen = false; });
    }

    private void ShowAdDialog(AdDto ad, int durationSeconds)
    {
        if (_adDialogOpen) return;
        _adDialogOpen = true;
        _adId = ad.Id;
        ShowAdOverlay(ad, durationSeconds,
            onCompleted: async () =>
            {
                _adDialogOpen = false;
                if (_adId is not null) await _api.AdsViewedAsync(_adId).ConfigureAwait(false);
                await TryConnectAsync(_adServerId).ConfigureAwait(false);
            },
            onCancelled: () => { _adDialogOpen = false; });
    }

    // ---------------------------------------------------- in-window ad
    // 1.1.54: the ad is an overlay INSIDE this window (AdOverlay in
    // MainWindow.xaml), fixed and centered with an X — never a
    // separate draggable top-level window like the old AdWindow.
    private DispatcherTimer? _adTimer;
    private DateTime _adStartedAt;
    private int _adTotalSeconds;
    private AdDto? _adCurrent;
    private Action? _adOnCompleted;
    private Action? _adOnCancelled;

    private void ShowAdOverlay(AdDto ad, int durationSeconds, Action onCompleted, Action onCancelled)
    {
        _adCurrent = ad;
        _adOnCompleted = onCompleted;
        _adOnCancelled = onCancelled;
        _adTotalSeconds = Math.Clamp(durationSeconds <= 0 ? 10 : durationSeconds, 1, 20);
        _adStartedAt = DateTime.UtcNow;
        AdText.Text = string.IsNullOrWhiteSpace(ad.Text) ? "تبلیغ" : ad.Text;
        AdOpenButton.Visibility = string.IsNullOrWhiteSpace(ad.LinkUrl) ? Visibility.Collapsed : Visibility.Visible;
        AdImage.Visibility = Visibility.Collapsed;
        AdCount.Text = _adTotalSeconds.ToString();
        AdOverlay.Visibility = Visibility.Visible;
        WriteUiStatus("ad-shown");
        _adTimer?.Stop();
        _adTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _adTimer.Tick += (_, _) =>
        {
            var elapsed = (DateTime.UtcNow - _adStartedAt).TotalSeconds;
            var left = Math.Max(0, (int)Math.Ceiling(_adTotalSeconds - elapsed));
            AdCount.Text = left.ToString();
            if (elapsed >= _adTotalSeconds) CloseAdOverlay(completed: true);
        };
        _adTimer.Start();
        _ = LoadAdImageAsync(ad);
    }

    private async Task LoadAdImageAsync(AdDto ad)
    {
        if (string.IsNullOrWhiteSpace(ad.ImageUrl)) return;
        var bytes = await _api.DownloadImageAsync(ad.ImageUrl).ConfigureAwait(true);
        if (bytes is null || bytes.Length == 0) return;
        try
        {
            var bitmap = new System.Windows.Media.Imaging.BitmapImage();
            using var stream = new MemoryStream(bytes);
            bitmap.BeginInit();
            bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            AdImage.Source = bitmap;
            AdImage.Visibility = Visibility.Visible;
        }
        catch { /* Broken image data: keep the text-only ad. */ }
    }

    private void CloseAdOverlay(bool completed)
    {
        if (AdOverlay.Visibility != Visibility.Visible) return;
        _adTimer?.Stop();
        AdOverlay.Visibility = Visibility.Collapsed;
        WriteUiStatus(completed ? "ad-completed" : "ad-cancelled");
        if (completed) _adOnCompleted?.Invoke();
        else _adOnCancelled?.Invoke();
        _adOnCompleted = null;
        _adOnCancelled = null;
        _adCurrent = null;
    }

    private void AdCloseButton_Click(object sender, RoutedEventArgs e)
        => CloseAdOverlay(completed: false);

    private void AdOpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (_adCurrent is null || string.IsNullOrWhiteSpace(_adCurrent.LinkUrl)) return;
        _ = _api.AdsClickAsync(_adCurrent.Id);
        OpenUrl(_adCurrent.LinkUrl);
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
        // 1.1.54: judge by what the user can SEE, not by the raw
        // collection — rows hidden by a filter/view are an empty page.
        if (VisibleServerCount() > 0)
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
        // 1.1.54: a bundled row has no engine Id until the engine merge
        // fills it in. Tapping it must not fire a connect with an empty
        // id (which could pop the ad and jump to Home — the "menus
        // hide" report). Say the engine is still coming up instead.
        if (string.IsNullOrEmpty(s.Id))
        {
            ServersCountText.Text = "موتور هنوز آماده نیست — چند ثانیه صبر کنید، لیست در حال بروزرسانی است.";
            ServersList.SelectedItem = null;
            return;
        }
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
        if (res is null)
        {
            // 1.1.56: ویژه must never be blank when the engine is down —
            // show the known plans locally; the engine refresh replaces
            // them when it answers.
            Dispatcher.Invoke(() =>
            {
                if (PlansList.ItemsSource is null)
                {
                    PlansList.ItemsSource = new List<PlanDto>
                    {
                        new() { Id = "sub_1", Days = 30, PriceToman = 50000, NameFa = "اشتراک ۱ ماهه", BuyUrl = "https://t.me/VPN5G_IRBot" },
                        new() { Id = "sub_3", Days = 90, PriceToman = 120000, NameFa = "اشتراک ۳ ماهه", BuyUrl = "https://t.me/VPN5G_IRBot" },
                        new() { Id = "sub_6", Days = 180, PriceToman = 200000, NameFa = "اشتراک ۶ ماهه", BuyUrl = "https://t.me/VPN5G_IRBot" },
                        new() { Id = "sub_12", Days = 365, PriceToman = 350000, NameFa = "اشتراک ۱۲ ماهه", BuyUrl = "https://t.me/VPN5G_IRBot" },
                    };
                    PlansEmptyText.Visibility = Visibility.Collapsed;
                }
                if (SubStatusText.Text.Contains("در حال بررسی"))
                    SubStatusText.Text = "موتور در حال آماده‌سازی است؛ طرح‌ها پایین نمایش داده شده‌اند.";
            });
            return;
        }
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
        // 1.1.53: hard deadline — if the quit sequence below has not
        // finished in 10 s, exit anyway. The old code could strand a
        // hidden, windowless Vpn5gWpf.exe forever (Dispatcher.Invoke
        // (Close) never runs when the UI thread is frozen), and the next
        // launch then exited silently on the single-instance mutex —
        // the "app does not come up at all" report (R1). A stuck quit
        // must never outlive the user's patience.
        _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ =>
        {
            if (!_quitCompleted) Environment.Exit(0);
        });
        _ = Task.Run(async () =>
        {
            // 1.1.53: the engine is supervised by the watchdog now.
            // POST /api/quit makes the engine exit 0, and the watchdog
            // exits on that clean exit by itself — it must NOT be killed
            // first, or the engine would just be restarted. Kill order
            // on the fallback path is watchdog FIRST, then the engine:
            // killing the engine while the watchdog lives makes the
            // watchdog restart it, which is exactly the old orphan loop.
            try { await _api.QuitAsync().ConfigureAwait(false); } catch { }
            try { await Task.Delay(800).ConfigureAwait(false); } catch { }
            try
            {
                if (await _api.GetConfigFastAsync().ConfigureAwait(false) is not null)
                {
                    foreach (var p in Process.GetProcessesByName("vpn5g-watchdog"))
                    {
                        try { p.Kill(); } catch { }
                        p.Dispose();
                    }
                    await Task.Delay(500).ConfigureAwait(false);
                    foreach (var p in Process.GetProcessesByName("vpn5g"))
                    {
                        try { p.Kill(); } catch { }
                        p.Dispose();
                    }
                }
            }
            catch { }
            _quitCompleted = true;
            Dispatcher.Invoke(() => Close());
        });
    }

    /// <summary>
    /// 1.1.54 CI self-test (VPN5G_UI_SELFTEST=1): click through every
    /// tab, show + close the in-window ad overlay, and write
    /// ui-status.json after each step. The CI gate asserts the nav
    /// stayed visible, servers are visible, and exactly ONE top-level
    /// window exists (the ad is an overlay, never a separate window).
    /// </summary>
    private async Task RunUiSelfTestAsync()
    {
        try
        {
            foreach (var tab in new[] { "servers", "premium", "account", "settings", "home", "servers" })
            {
                SwitchTab(tab);
                await Task.Delay(400);
                WriteUiStatus("selftest:" + tab);
            }
            ShowAdOverlay(new AdDto { Id = "selftest", Text = "تبلیغ آزمایشی" }, 3,
                onCompleted: () => WriteUiStatus("selftest:ad-completed"),
                onCancelled: () => WriteUiStatus("selftest:ad-cancelled"));
            WriteUiStatus("selftest:ad-shown");
            await Task.Delay(800);
            CloseAdOverlay(completed: false);
            WriteUiStatus("selftest:done");
        }
        catch (Exception ex)
        {
            WriteEngineLog($"ui selftest failed: {ex.GetType().Name}: {ex.Message}");
        }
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
        // 1.1.54: BottomNav is NOT animated at all — a transform on the
        // nav is one dropped clock away from "menus disappeared".
        var children = new FrameworkElement[] { VersionText };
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
