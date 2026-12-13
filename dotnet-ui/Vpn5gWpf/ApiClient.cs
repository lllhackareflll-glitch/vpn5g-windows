using System.ComponentModel;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vpn5gWpf;

// ---------------------------------------------------------------------------
// DTOs — JSON shapes of the local engine API (vpn5g.exe, 127.0.0.1:17890).
// Field names mirror api.go / session.go / update.go exactly.
// ---------------------------------------------------------------------------

public sealed class StatusDto
{
    [JsonPropertyName("connected")] public bool Connected { get; set; }
    [JsonPropertyName("reconnecting")] public bool Reconnecting { get; set; }
    [JsonPropertyName("session_minutes")] public int SessionMinutes { get; set; }
    [JsonPropertyName("unlimited")] public bool Unlimited { get; set; }
    [JsonPropertyName("subscriber")] public bool Subscriber { get; set; }
    [JsonPropertyName("gift")] public bool Gift { get; set; }
    [JsonPropertyName("plan")] public string? Plan { get; set; }
    [JsonPropertyName("remaining_days")] public int RemainingDays { get; set; }
    [JsonPropertyName("server_id")] public string? ServerId { get; set; }
    [JsonPropertyName("server_name")] public string? ServerName { get; set; }
    [JsonPropertyName("country")] public string? Country { get; set; }
    [JsonPropertyName("protocol")] public string? Protocol { get; set; }
    [JsonPropertyName("ping_ms")] public long PingMs { get; set; }
    [JsonPropertyName("started_at")] public string? StartedAt { get; set; }
    [JsonPropertyName("remaining_seconds")] public int? RemainingSeconds { get; set; }
    [JsonPropertyName("speeds_available")] public bool SpeedsAvailable { get; set; }
    [JsonPropertyName("down_bps")] public long DownBps { get; set; }
    [JsonPropertyName("up_bps")] public long UpBps { get; set; }
    [JsonPropertyName("servers_count")] public int ServersCount { get; set; }
    [JsonPropertyName("servers_updated_at")] public string? ServersUpdatedAt { get; set; }
    [JsonPropertyName("servers_refreshing")] public bool ServersRefreshing { get; set; }
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("volume_exceeded")] public bool VolumeExceeded { get; set; }
    [JsonPropertyName("update_available")] public bool UpdateAvailable { get; set; }
    [JsonPropertyName("latest_version")] public string? LatestVersion { get; set; }
}

public sealed class ConfigDto
{
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("proxy_port")] public int ProxyPort { get; set; }
    [JsonPropertyName("ui_port")] public int UiPort { get; set; }
    [JsonPropertyName("stats_port")] public int StatsPort { get; set; }
    [JsonPropertyName("session_minutes")] public int SessionMinutes { get; set; }
    [JsonPropertyName("free_limit")] public int FreeLimit { get; set; }
    [JsonPropertyName("telegram")] public string? Telegram { get; set; }
}

/// <summary>
/// One server row. Implements INotifyPropertyChanged so the merge step
/// (fresh ping / free / allowed) updates the visible row in place without
/// rebuilding the list — rebuilding would lose scroll position and flicker.
/// </summary>
public sealed class ServerDto : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private long _pingMs;
    private bool _free;
    private bool _allowed;
    private string? _name;
    private string? _country;
    private string? _countryFa;
    private string? _flag;
    private string? _protocol;

    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("protocol")]
    public string? Protocol
    {
        get => _protocol;
        set { if (_protocol != value) { _protocol = value; OnPropertyChanged(); } }
    }
    [JsonPropertyName("country")]
    public string? Country
    {
        get => _country;
        set { if (_country != value) { _country = value; OnPropertyChanged(); OnPropertyChanged(nameof(GroupKey)); } }
    }
    [JsonPropertyName("country_code")] public string? CountryCode { get; set; }
    [JsonPropertyName("country_fa")]
    public string? CountryFa
    {
        get => _countryFa;
        set { if (_countryFa != value) { _countryFa = value; OnPropertyChanged(); OnPropertyChanged(nameof(GroupKey)); } }
    }
    [JsonPropertyName("flag")]
    public string? Flag
    {
        get => _flag;
        set { if (_flag != value) { _flag = value; OnPropertyChanged(); OnPropertyChanged(nameof(GroupKey)); } }
    }
    [JsonPropertyName("tls_proven")] public bool TlsProven { get; set; }
    [JsonPropertyName("name")]
    public string? Name
    {
        get => _name;
        set { if (_name != value) { _name = value; OnPropertyChanged(); } }
    }
    [JsonPropertyName("uri")] public string? Uri { get; set; }
    [JsonPropertyName("host")] public string? Host { get; set; }
    [JsonPropertyName("port")] public int Port { get; set; }
    [JsonPropertyName("ping_ms")]
    public long PingMs
    {
        get => _pingMs;
        set { if (_pingMs != value) { _pingMs = value; OnPropertyChanged(); OnPropertyChanged(nameof(PingText)); } }
    }

    /// <summary>Ping display: "123ms" when measured, "—" while
    /// unmeasured (1.1.49: unmeasured servers are shown, not hidden).</summary>
    public string PingText => _pingMs > 0 ? $"{_pingMs}ms" : "—";
    [JsonPropertyName("free")]
    public bool Free
    {
        get => _free;
        set { if (_free != value) { _free = value; OnPropertyChanged(); } }
    }
    [JsonPropertyName("allowed")]
    public bool Allowed
    {
        get => _allowed;
        set { if (_allowed != value) { _allowed = value; OnPropertyChanged(); OnPropertyChanged(nameof(GroupKey)); } }
    }

    /// <summary>
    /// Group key for the server list: the country (flag + Persian name),
    /// like Android's country sections. The tab filter (free / special /
    /// sanctioned) decides which servers are shown; inside a tab they are
    /// grouped by country.
    /// </summary>
    public string GroupKey
        => $"{Flag ?? ""} {CountryFa ?? Country ?? "سایر"}".Trim();

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class CountryGroupDto
{
    [JsonPropertyName("code")] public string? Code { get; set; }
    [JsonPropertyName("label")] public string? Label { get; set; }
    [JsonPropertyName("flag")] public string? Flag { get; set; }
    [JsonPropertyName("count")] public int Count { get; set; }
}

public sealed class ServersDto
{
    [JsonPropertyName("servers")] public List<ServerDto> Servers { get; set; } = new();
    [JsonPropertyName("count")] public int Count { get; set; }
    [JsonPropertyName("updated_at")] public string? UpdatedAt { get; set; }
    [JsonPropertyName("refreshing")] public bool Refreshing { get; set; }
    [JsonPropertyName("refresh")] public RefreshStatusDto? Refresh { get; set; }
    [JsonPropertyName("groups")] public List<CountryGroupDto> Groups { get; set; } = new();
    [JsonPropertyName("groups_premium")] public List<CountryGroupDto> GroupsPremium { get; set; } = new();
    [JsonPropertyName("groups_sanctioned")] public List<CountryGroupDto> GroupsSanctioned { get; set; } = new();
}

/// <summary>Last refresh outcome, so the UI can explain an empty list.</summary>
public sealed class RefreshStatusDto
{
    [JsonPropertyName("fetched")] public int Fetched { get; set; }
    [JsonPropertyName("published")] public int Published { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
}

/// <summary>This install's device fingerprint (GET /api/device).</summary>
public sealed class DeviceDto
{
    [JsonPropertyName("device_id")] public string? DeviceId { get; set; }
    [JsonPropertyName("device_type")] public string? DeviceType { get; set; }
}

/// <summary>Instagram Safe Mode state (GET/POST /api/safemode).</summary>
public sealed class SafeModeDto
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("country")] public string? Country { get; set; }
    [JsonPropertyName("pinned")] public string? Pinned { get; set; }
    [JsonPropertyName("subscriber")] public bool Subscriber { get; set; }
    [JsonPropertyName("locked")] public bool Locked { get; set; }
}

public sealed class AdDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("image_url")] public string? ImageUrl { get; set; }
    [JsonPropertyName("link_url")] public string? LinkUrl { get; set; }
}

public sealed class ConnectResult
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string? Message { get; set; }
    public string? Telegram { get; set; }
    public AdDto? Ad { get; set; }
    public int DurationSeconds { get; set; }
}

public sealed class StartupAdResponse
{
    [JsonPropertyName("ad")] public AdDto? Ad { get; set; }
    [JsonPropertyName("duration_seconds")] public int DurationSeconds { get; set; }
}

public sealed class StatsDto
{
    [JsonPropertyName("connected")] public bool Connected { get; set; }
    [JsonPropertyName("server_id")] public string? ServerId { get; set; }
    [JsonPropertyName("down_bps")] public long DownBps { get; set; }
    [JsonPropertyName("up_bps")] public long UpBps { get; set; }
    [JsonPropertyName("down_total")] public long DownTotal { get; set; }
    [JsonPropertyName("up_total")] public long UpTotal { get; set; }
    [JsonPropertyName("available")] public bool Available { get; set; }
}

public sealed class SubscriptionDto
{
    [JsonPropertyName("signed_in")] public bool SignedIn { get; set; }
    [JsonPropertyName("email")] public string? Email { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("plan")] public string? Plan { get; set; }
    [JsonPropertyName("subscriber")] public bool Subscriber { get; set; }
    [JsonPropertyName("gift")] public bool Gift { get; set; }
    [JsonPropertyName("remaining_days")] public int RemainingDays { get; set; }
    [JsonPropertyName("expires_at")] public string? ExpiresAt { get; set; }
    [JsonPropertyName("volume_limited")] public bool VolumeLimited { get; set; }
    [JsonPropertyName("volume_gb")] public double? VolumeGb { get; set; }
    [JsonPropertyName("used_bytes")] public long UsedBytes { get; set; }
    [JsonPropertyName("used_gb")] public double UsedGb { get; set; }
    [JsonPropertyName("remaining_gb")] public double? RemainingGb { get; set; }
    [JsonPropertyName("usage_percent")] public double? UsagePercent { get; set; }
    [JsonPropertyName("volume_exceeded")] public bool VolumeExceeded { get; set; }
    [JsonPropertyName("device_ok")] public bool DeviceOk { get; set; }
    [JsonPropertyName("device_status")] public string? DeviceStatus { get; set; }
}

public sealed class PlanDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("days")] public int Days { get; set; }
    [JsonPropertyName("price_toman")] public long PriceToman { get; set; }
    [JsonPropertyName("name_fa")] public string? NameFa { get; set; }
    [JsonPropertyName("gb")] public double Gb { get; set; }
    [JsonPropertyName("buy_url")] public string? BuyUrl { get; set; }
}

public sealed class PlansDto
{
    [JsonPropertyName("plans")] public List<PlanDto> Plans { get; set; } = new();
}

public sealed class AnnouncementDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("image_url")] public string? ImageUrl { get; set; }
    [JsonPropertyName("link_url")] public string? LinkUrl { get; set; }
}

public sealed class AnnouncementResponse
{
    [JsonPropertyName("announcement")] public AnnouncementDto? Announcement { get; set; }
}

public sealed class RedeemResult
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string? Plan { get; set; }
    public int RemainingDays { get; set; }
    public bool ServersUnlocked { get; set; }
}

public sealed class AuthStatusDto
{
    [JsonPropertyName("signed_in")] public bool SignedIn { get; set; }
    [JsonPropertyName("email")] public string? Email { get; set; }
}

public sealed class AuthResult
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string? Email { get; set; }
    public string? Note { get; set; }
}

public sealed class UpdateSnapshot
{
    [JsonPropertyName("current_version")] public string? CurrentVersion { get; set; }
    [JsonPropertyName("update_available")] public bool UpdateAvailable { get; set; }
    [JsonPropertyName("latest_version")] public string? LatestVersion { get; set; }
    [JsonPropertyName("checked_at")] public string? CheckedAt { get; set; }
    [JsonPropertyName("state")] public string? State { get; set; }
    [JsonPropertyName("downloaded")] public long Downloaded { get; set; }
    [JsonPropertyName("total")] public long Total { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
}

public sealed class ProfileLinkDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("label_fa")] public string? LabelFa { get; set; }
    [JsonPropertyName("url")] public string? Url { get; set; }
    [JsonPropertyName("icon")] public string? Icon { get; set; }
    [JsonPropertyName("coming_soon")] public bool ComingSoon { get; set; }
}

// ---------------------------------------------------------------------------
// ApiClient — all calls are async and never touch the UI thread; every call
// fails soft (returns null / a failed result) so a dead engine shows an
// error state instead of freezing the window.
// ---------------------------------------------------------------------------

public sealed class ApiClient : IDisposable
{
    public const string EngineBaseUrl = "http://127.0.0.1:17890";
    public const string AppConfigUrl =
        "https://atvcpfnnmwguhjvhbbfj.supabase.co/storage/v1/object/public/vpn5g-config/app_config.json";

    /// <summary>Supabase REST endpoint for automatic diagnostics rows.</summary>
    public const string DiagnosticsUrl =
        "https://atvcpfnnmwguhjvhbbfj.supabase.co/rest/v1/diagnostics";

    /// <summary>
    /// Supabase anon key — a PUBLIC client key by design (the same key the
    /// Go engine ships in auth.go); it only allows what the diagnostics
    /// table's RLS policy grants (INSERT). Never a service key.
    /// </summary>
    public const string SupabaseAnonKey =
        "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpc3MiOiJzdXBhYmFzZSIsInJlZiI6ImF0dmNwZm5ubXdndWhqdmhiYmZqIiwicm9sZSI6ImFub24iLCJpYXQiOjE3OTU0MzQ1MjUsImV4cCI6MjExMTAxMDUyNX0.4Xm5jUrfVP3rkGBFbWaaY6xJ9BBBONaWzevUNbFg6J4";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false })
    {
        BaseAddress = new Uri(EngineBaseUrl),
        Timeout = TimeSpan.FromSeconds(8),
    };

    private readonly HttpClient _remote = new(new SocketsHttpHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(6),
    };

    public void Dispose()
    {
        _http.Dispose();
        _remote.Dispose();
    }

    private async Task<T?> GetAsync<T>(string path, CancellationToken ct = default) where T : class
    {
        try
        {
            using var res = await _http.GetAsync(path, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            return await res.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private async Task<JsonElement?> PostJsonAsync(string path, object body, CancellationToken ct = default)
    {
        try
        {
            using var res = await _http.PostAsJsonAsync(path, body, JsonOptions, ct).ConfigureAwait(false);
            var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return null;
            return JsonSerializer.Deserialize<JsonElement>(text, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static string? ElString(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool ElBool(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    public Task<StatusDto?> GetStatusAsync(CancellationToken ct = default)
        => GetAsync<StatusDto>("/api/status", ct);

    public Task<ConfigDto?> GetConfigAsync(CancellationToken ct = default)
        => GetAsync<ConfigDto>("/api/config", ct);

    /// <summary>
    /// 1.1.53: the engine probe used by every retry loop. The shared
    /// HttpClient times out after 8 s, so a hung engine (accepts the
    /// connection, never answers) made each poll of a retry loop cost
    /// 8 s — the 1.1.52 replace/kill loops could run ~8 minutes. The
    /// 2 s probe bounds every loop; the watchdog (not the UI) owns the
    /// slow recovery work.
    /// </summary>
    public async Task<ConfigDto?> GetConfigFastAsync(CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(2));
        return await GetAsync<ConfigDto>("/api/config", cts.Token).ConfigureAwait(false);
    }

    public Task<ServersDto?> GetServersAsync(CancellationToken ct = default)
        => GetAsync<ServersDto>("/api/servers", ct);

    /// <summary>GET /api/device — this install's device fingerprint.</summary>
    public Task<DeviceDto?> GetDeviceIdAsync(CancellationToken ct = default)
        => GetAsync<DeviceDto>("/api/device", ct);

    /// <summary>POST /api/servers/refresh — manual fast refresh (≤5 s).</summary>
    public async Task<bool> RefreshServersAsync(CancellationToken ct = default)
    {
        var el = await PostJsonAsync("/api/servers/refresh", new { }, ct).ConfigureAwait(false);
        return el is not null && ElBool(el.Value, "ok");
    }

    public Task<SafeModeDto?> GetSafeModeAsync(CancellationToken ct = default)
        => GetAsync<SafeModeDto>("/api/safemode", ct);

    public async Task<SafeModeDto?> SetSafeModeAsync(bool enabled, string country, CancellationToken ct = default)
    {
        var el = await PostJsonAsync("/api/safemode", new { enabled, country = country ?? "" }, ct).ConfigureAwait(false);
        if (el is null) return null;
        return new SafeModeDto
        {
            Enabled = ElBool(el.Value, "enabled"),
            Country = ElString(el.Value, "country"),
            Pinned = ElString(el.Value, "pinned"),
            Subscriber = ElBool(el.Value, "subscriber"),
            Locked = ElBool(el.Value, "locked"),
        };
    }

    public Task<StatsDto?> GetStatsAsync(CancellationToken ct = default)
        => GetAsync<StatsDto>("/api/stats", ct);

    public Task<SubscriptionDto?> GetSubscriptionAsync(CancellationToken ct = default)
        => GetAsync<SubscriptionDto>("/api/subscription", ct);

    public Task<PlansDto?> GetPlansAsync(CancellationToken ct = default)
        => GetAsync<PlansDto>("/api/plans", ct);

    public async Task<AnnouncementDto?> GetAnnouncementAsync(CancellationToken ct = default)
    {
        var res = await GetAsync<AnnouncementResponse>("/api/announcement", ct).ConfigureAwait(false);
        return res?.Announcement;
    }

    public Task<AuthStatusDto?> GetAuthStatusAsync(CancellationToken ct = default)
        => GetAsync<AuthStatusDto>("/api/auth/status", ct);

    public Task<UpdateSnapshot?> GetUpdateStatusAsync(CancellationToken ct = default)
        => GetAsync<UpdateSnapshot>("/api/update/status", ct);

    public Task<UpdateSnapshot?> CheckUpdateAsync(bool force = false, CancellationToken ct = default)
        => GetAsync<UpdateSnapshot>(force ? "/api/update/check?force=1" : "/api/update/check", ct);

    public async Task<ConnectResult> ConnectAsync(string? serverId, CancellationToken ct = default)
    {
        // A longer timeout: connecting starts xray and can take seconds.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        var el = await PostJsonAsync("/api/connect", new { server_id = serverId ?? "" }, cts.Token).ConfigureAwait(false);
        if (el is null) return new ConnectResult { Error = "engine_unreachable" };
        var e = el.Value;
        var result = new ConnectResult
        {
            Ok = ElBool(e, "ok"),
            Error = ElString(e, "error"),
            Message = ElString(e, "message"),
            Telegram = ElString(e, "telegram"),
        };
        if (e.TryGetProperty("ad", out var ad) && ad.ValueKind == JsonValueKind.Object)
        {
            result.Ad = new AdDto
            {
                Id = ElString(ad, "id"),
                Text = ElString(ad, "text"),
                ImageUrl = ElString(ad, "image_url"),
                LinkUrl = ElString(ad, "link_url"),
            };
        }
        if (e.TryGetProperty("duration_seconds", out var d) && d.ValueKind == JsonValueKind.Number)
            result.DurationSeconds = d.GetInt32();
        return result;
    }

    public async Task<bool> DisconnectAsync(CancellationToken ct = default)
    {
        var el = await PostJsonAsync("/api/disconnect", new { }, ct).ConfigureAwait(false);
        return el is not null && ElBool(el.Value, "ok");
    }

    public async Task QuitAsync()
    {
        // Best effort: the engine exits by itself after answering.
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var res = await _http.PostAsync("/api/quit", null, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Engine already gone — nothing to quit.
        }
    }

    public async Task<RedeemResult> RedeemAsync(string code, CancellationToken ct = default)
    {
        var el = await PostJsonAsync("/api/redeem", new { code }, ct).ConfigureAwait(false);
        if (el is null) return new RedeemResult { Error = "engine_unreachable" };
        var e = el.Value;
        var result = new RedeemResult
        {
            Ok = ElBool(e, "ok"),
            Error = ElString(e, "error"),
            Plan = ElString(e, "plan"),
        };
        if (e.TryGetProperty("remaining_days", out var d) && d.ValueKind == JsonValueKind.Number)
            result.RemainingDays = d.GetInt32();
        if (e.TryGetProperty("servers_unlocked", out var u) && u.ValueKind == JsonValueKind.True)
            result.ServersUnlocked = true;
        return result;
    }

    public async Task AdsViewedAsync(string? adId)
    {
        try { await PostJsonAsync("/api/ads/viewed", new { ad_id = adId ?? "" }).ConfigureAwait(false); } catch { }
    }

    /// <summary>Startup gift ad (GET /api/ads/startup): null when nothing is due.</summary>
    public Task<StartupAdResponse?> GetStartupGiftAdAsync(CancellationToken ct = default)
        => GetAsync<StartupAdResponse>("/api/ads/startup", ct);

    /// <summary>Startup gift ad countdown completed: records the view only — never a connect.</summary>
    public async Task StartupAdViewedAsync(string? adId)
    {
        try { await PostJsonAsync("/api/ads/startup-viewed", new { ad_id = adId ?? "" }).ConfigureAwait(false); } catch { }
    }

    public async Task AdsClickAsync(string? adId)
    {
        try { await PostJsonAsync("/api/ads/click", new { ad_id = adId ?? "" }).ConfigureAwait(false); } catch { }
    }

    public async Task<AuthResult> AuthAsync(string path, string email, string password, CancellationToken ct = default)
    {
        var el = await PostJsonAsync(path, new { email, password }, ct).ConfigureAwait(false);
        if (el is null) return new AuthResult { Error = "engine_unreachable" };
        return new AuthResult
        {
            Ok = ElBool(el.Value, "ok"),
            Error = ElString(el.Value, "error"),
            Email = ElString(el.Value, "email"),
            Note = ElString(el.Value, "note"),
        };
    }

    public Task<AuthResult> LoginAsync(string email, string password, CancellationToken ct = default)
        => AuthAsync("/api/auth/login", email, password, ct);

    public Task<AuthResult> SignupAsync(string email, string password, CancellationToken ct = default)
        => AuthAsync("/api/auth/signup", email, password, ct);

    public async Task<AuthResult> RecoverAsync(string email, CancellationToken ct = default)
    {
        var el = await PostJsonAsync("/api/auth/recover", new { email }, ct).ConfigureAwait(false);
        if (el is null) return new AuthResult { Error = "engine_unreachable" };
        return new AuthResult
        {
            Ok = ElBool(el.Value, "ok"),
            Error = ElString(el.Value, "error"),
            Note = ElString(el.Value, "note"),
        };
    }

    public async Task LogoutAsync()
    {
        try { await PostJsonAsync("/api/auth/logout", new { }).ConfigureAwait(false); } catch { }
    }

    public async Task<(bool Ok, string? Error)> UpdateDownloadAsync(CancellationToken ct = default)
    {
        var el = await PostJsonAsync("/api/update/download", new { }, ct).ConfigureAwait(false);
        if (el is null) return (false, "engine_unreachable");
        return (ElBool(el.Value, "ok"), ElString(el.Value, "error"));
    }

    public async Task<(bool Ok, string? Error)> UpdateApplyAsync(CancellationToken ct = default)
    {
        var el = await PostJsonAsync("/api/update/apply", new { }, ct).ConfigureAwait(false);
        if (el is null) return (false, "engine_unreachable");
        return (ElBool(el.Value, "ok"), ElString(el.Value, "error"));
    }

    /// <summary>
    /// Bot-published profile links ("من") from the public app_config.
    /// Fail-open: an empty list when the fetch fails; the UI falls back to
    /// the three fixed links (website / bot / channel).
    /// </summary>
    public async Task<List<ProfileLinkDto>> GetProfileLinksAsync(CancellationToken ct = default)
    {
        try
        {
            using var res = await _remote.GetAsync(AppConfigUrl, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return new List<ProfileLinkDto>();
            using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("profile_links", out var links)) return new List<ProfileLinkDto>();
            var list = new List<ProfileLinkDto>();
            foreach (var item in links.EnumerateArray())
            {
                list.Add(new ProfileLinkDto
                {
                    Id = ElString(item, "id"),
                    LabelFa = ElString(item, "label_fa"),
                    Url = ElString(item, "url"),
                    Icon = ElString(item, "icon"),
                    ComingSoon = ElBool(item, "coming_soon"),
                });
            }
            return list;
        }
        catch
        {
            return new List<ProfileLinkDto>();
        }
    }

    /// <summary>
    /// POST a diagnostics row to Supabase (1.1.50: automatic log upload —
    /// the user never sends engine.log by hand). Best-effort: never
    /// throws, returns false on any failure (including 404/403 when the
    /// diagnostics table/policy has not been set up yet — see
    /// supabase-diagnostics.sql). No secrets: counts + refresh status +
    /// a filtered tail of engine.log only, never server URIs.
    /// 1.1.52: the JSON is built by BuildDiagnosticsJson so the UI can
    /// save the exact payload to a local outbox file BEFORE posting —
    /// a row must survive even if the user closes the app mid-upload.
    /// </summary>
    public static string BuildDiagnosticsJson(string reason, string uiVersion, string? engineVersion, string? deviceId, int serversCount, int fetched, int published, string? refreshError, IEnumerable<string> logTail)
        => JsonSerializer.Serialize(new
        {
            app = "vpn5g-windows",
            engine_version = engineVersion ?? "",
            ui_version = uiVersion,
            device_id = deviceId ?? "",
            reason,
            servers_count = serversCount,
            fetched,
            published,
            refresh_error = refreshError ?? "",
            uptime_seconds = 0,
            platform = "windows",
            log_tail = logTail,
        }, JsonOptions);

    /// <summary>POST an already-built diagnostics JSON payload. See UploadDiagnosticsAsync.</summary>
    public async Task<bool> UploadDiagnosticsJsonAsync(string json, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, DiagnosticsUrl);
            req.Headers.TryAddWithoutValidation("apikey", SupabaseAnonKey);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + SupabaseAnonKey);
            req.Headers.TryAddWithoutValidation("Prefer", "return=minimal");
            req.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var res = await _remote.SendAsync(req, cts.Token).ConfigureAwait(false);
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> UploadDiagnosticsAsync(string reason, string uiVersion, string? engineVersion, string? deviceId, int serversCount, int fetched, int published, string? refreshError, IEnumerable<string> logTail, CancellationToken ct = default)
        => await UploadDiagnosticsJsonAsync(
            BuildDiagnosticsJson(reason, uiVersion, engineVersion, deviceId, serversCount, fetched, published, refreshError, logTail), ct)
            .ConfigureAwait(false);

    /// <summary>Download a remote image (ad banner) as bytes. Null on any failure.</summary>
    public async Task<byte[]?> DownloadImageAsync(string url, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var res = await _remote.GetAsync(url, cts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            return await res.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }
}
