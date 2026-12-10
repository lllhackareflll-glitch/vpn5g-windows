using System.IO;

namespace Vpn5gWpf;

// ---------------------------------------------------------------------------
// AppStrings — first-launch language picker (Android 1.1.41 parity).
// The main chrome (nav, tabs, titles, buttons, status lines) is
// localized in fa / en / az; secondary descriptions stay Persian for
// now. The choice is remembered in %LOCALAPPDATA%\TAHA VPN 5G\language
// and the picker shows once.
// ---------------------------------------------------------------------------

public static class AppStrings
{
    public const string DefaultLanguage = "fa";

    private static readonly Dictionary<string, Dictionary<string, string>> Table = new()
    {
        ["nav_home"] = new() { ["fa"] = "خانه", ["en"] = "Home", ["az"] = "Ev" },
        ["nav_servers"] = new() { ["fa"] = "سرورها", ["en"] = "Servers", ["az"] = "Serverlər" },
        ["nav_premium"] = new() { ["fa"] = "ویژه", ["en"] = "Premium", ["az"] = "Premium" },
        ["nav_account"] = new() { ["fa"] = "حساب", ["en"] = "Account", ["az"] = "Hesab" },
        ["nav_settings"] = new() { ["fa"] = "تنظیمات", ["en"] = "Settings", ["az"] = "Ayarlar" },
        ["search_placeholder"] = new() { ["fa"] = "جستجوی سرور یا کشور…", ["en"] = "Search server or country…", ["az"] = "Server və ya ölkə axtar…" },
        ["tab_free"] = new() { ["fa"] = "رایگان", ["en"] = "Free", ["az"] = "Pulsuz" },
        ["tab_special"] = new() { ["fa"] = "ویژه", ["en"] = "Special", ["az"] = "Xüsusi" },
        ["tab_sanctioned"] = new() { ["fa"] = "تحریم‌شده", ["en"] = "Sanctioned", ["az"] = "Sanksiyalı" },
        ["refresh_list"] = new() { ["fa"] = "↻ بروزرسانی لیست", ["en"] = "↻ Refresh list", ["az"] = "↻ Siyahını yenilə" },
        ["gift_open"] = new() { ["fa"] = "🎁 کد هدیه", ["en"] = "🎁 Gift code", ["az"] = "🎁 Hədiyyə kodu" },
        ["gift_redeem"] = new() { ["fa"] = "فعال کردن", ["en"] = "Activate", ["az"] = "Aktivləşdir" },
        ["redeem_button"] = new() { ["fa"] = "فعال کردن اشتراک", ["en"] = "Activate subscription", ["az"] = "Abunəliyi aktivləşdir" },
        ["login"] = new() { ["fa"] = "ورود", ["en"] = "Sign in", ["az"] = "Daxil ol" },
        ["signup"] = new() { ["fa"] = "ثبت‌نام", ["en"] = "Sign up", ["az"] = "Qeydiyyat" },
        ["forgot"] = new() { ["fa"] = "رمز عبور را فراموش کردم", ["en"] = "I forgot my password", ["az"] = "Şifrəmi unutdum" },
        ["logout"] = new() { ["fa"] = "خروج از حساب", ["en"] = "Sign out", ["az"] = "Hesabdan çıx" },
        ["check_update"] = new() { ["fa"] = "بررسی بروزرسانی", ["en"] = "Check for updates", ["az"] = "Yeniləmələri yoxla" },
        ["open_folder"] = new() { ["fa"] = "باز کردن پوشه‌ی برنامه", ["en"] = "Open app folder", ["az"] = "Proqram qovluğunu aç" },
        ["retry"] = new() { ["fa"] = "تلاش دوباره", ["en"] = "Retry", ["az"] = "Yenidən cəhd et" },
        ["copy"] = new() { ["fa"] = "کپی", ["en"] = "Copy", ["az"] = "Kopyala" },
        ["connect"] = new() { ["fa"] = "اتصال", ["en"] = "Connect", ["az"] = "Qoşul" },
        ["premium_title"] = new() { ["fa"] = "ویژه ✨", ["en"] = "Premium ✨", ["az"] = "Premium ✨" },
        ["redeem_title"] = new() { ["fa"] = "ثبت کد اشتراک خریداری‌شده", ["en"] = "Enter your purchased code", ["az"] = "Alınmış kodu daxil edin" },
        ["plans_title"] = new() { ["fa"] = "طرح‌های اشتراک", ["en"] = "Plans", ["az"] = "Planlar" },
        ["buy_title"] = new() { ["fa"] = "خرید کد اشتراک", ["en"] = "Buy a code", ["az"] = "Kod al" },
        ["auth_title"] = new() { ["fa"] = "ورود / ثبت‌نام", ["en"] = "Sign in / Sign up", ["az"] = "Daxil ol / Qeydiyyat" },
        ["session_title"] = new() { ["fa"] = "مصرف این جلسه", ["en"] = "This session", ["az"] = "Bu sessiya" },
        ["links_title"] = new() { ["fa"] = "پیوندها", ["en"] = "Links", ["az"] = "Keçidlər" },
        ["autostart_title"] = new() { ["fa"] = "اجرا با شروع ویندوز", ["en"] = "Start with Windows", ["az"] = "Windows ilə başla" },
        ["update_title"] = new() { ["fa"] = "بروزرسانی", ["en"] = "Updates", ["az"] = "Yeniləmələr" },
        ["about_title"] = new() { ["fa"] = "درباره", ["en"] = "About", ["az"] = "Haqqında" },
        ["device_label"] = new() { ["fa"] = "شناسه دستگاه", ["en"] = "Device ID", ["az"] = "Cihaz ID" },
        ["recommended_label"] = new() { ["fa"] = "سریع‌ترین سرور رایگان ⭐", ["en"] = "Fastest free server ⭐", ["az"] = "Ən sürətli pulsuz server ⭐" },
        ["status_connected"] = new() { ["fa"] = "متصل", ["en"] = "Connected", ["az"] = "Qoşuldu" },
        ["status_disconnected"] = new() { ["fa"] = "قطع است", ["en"] = "Disconnected", ["az"] = "Qoşulmayıb" },
        ["status_reconnecting"] = new() { ["fa"] = "در حال اتصال مجدد…", ["en"] = "Reconnecting…", ["az"] = "Yenidən qoşulur…" },
        ["reconnecting_detail"] = new() { ["fa"] = "اتصال قطع شد؛ در حال اتصال به سرور دیگر…", ["en"] = "Connection lost; connecting to another server…", ["az"] = "Bağlantı kəsildi; başqa serverə qoşulur…" },
        ["no_server_selected"] = new() { ["fa"] = "سروری انتخاب نشده — از تب سرورها یکی را انتخاب کنید", ["en"] = "No server selected — pick one from Servers", ["az"] = "Server seçilməyib — Serverlərdən seçin" },
        ["server_selected"] = new() { ["fa"] = "سرور انتخاب شده — برای اتصال دکمه را بزنید", ["en"] = "Server selected — press the button to connect", ["az"] = "Server seçildi — qoşulmaq üçün düyməni basın" },
        ["statusbar_disconnected"] = new() { ["fa"] = "قطع است — از تب سرورها یک سرور را انتخاب کنید", ["en"] = "Disconnected — pick a server from Servers", ["az"] = "Qoşulmayıb — Serverlərdən server seçin" },
        ["no_announcement"] = new() { ["fa"] = "اعلان جدیدی نیست.", ["en"] = "No new announcements.", ["az"] = "Yeni bildiriş yoxdur." },
        ["empty_fetch_failed"] = new() { ["fa"] = "دریافت لیست سرورها ناموفق شد — اینترنت را بررسی کنید و دوباره تلاش کنید.", ["en"] = "Couldn't fetch the server list — check your connection and retry.", ["az"] = "Server siyahısı alına bilmədi — bağlantını yoxlayıb yenidən cəhd edin." },
        ["empty_engine_unreachable"] = new() { ["fa"] = "ارتباط با موتور برنامه برقرار نشد — برنامه را ببندید و دوباره باز کنید، یا «تلاش دوباره» را بزنید.", ["en"] = "Couldn't reach the app engine — restart the app or press retry.", ["az"] = "Proqram mühərrikinə qoşulmaq olmadı — proqramı yenidən başladın və ya yenidən cəhd edin." },
        ["empty_none"] = new() { ["fa"] = "سروری پیدا نشد.", ["en"] = "No servers found.", ["az"] = "Server tapılmadı." },
        ["empty_loading"] = new() { ["fa"] = "در حال دریافت سرورها…", ["en"] = "Loading servers…", ["az"] = "Serverlər yüklənir…" },
        ["update_latest"] = new() { ["fa"] = "نسخه‌ی فعلی {0} است؛ جدیدترین نسخه را دارید.", ["en"] = "Version {0} is the latest.", ["az"] = "{0} versiyası ən sonuncudur." },
        ["update_new"] = new() { ["fa"] = "نسخه‌ی جدید {0} موجود است.", ["en"] = "New version {0} is available.", ["az"] = "Yeni {0} versiyası mövcuddur." },
        ["about_text"] = new() { ["fa"] = "نسخه {0} — برنامه‌ی بومی ویندوز (WPF). بدون مرورگر و بدون نصب چیزی اضافه.", ["en"] = "Version {0} — native Windows app (WPF). No browser, nothing extra to install.", ["az"] = "Versiya {0} — yerli Windows proqramı (WPF). Brauzersiz, əlavə quraşdırma yoxdur." },
        ["update_settings"] = new() { ["fa"] = "نسخه‌ی فعلی {0} است. هر ۶۰ ثانیه خودکار بررسی می‌شود.", ["en"] = "Current version is {0}. Checked automatically every 60 seconds.", ["az"] = "Cari versiya {0}-dir. Hər 60 saniyədə avtomatik yoxlanılır." },
    };

    private static string _language = DefaultLanguage;
    public static string Language => _language;

    public static string Get(string key)
    {
        if (Table.TryGetValue(key, out var langs) && langs.TryGetValue(_language, out var v)) return v;
        if (Table.TryGetValue(key, out var fallback) && fallback.TryGetValue("fa", out var fv)) return fv;
        return key;
    }

    public static string Get(string key, params object[] args) => string.Format(Get(key), args);

    public static void SetLanguage(string code)
    {
        if (code is "fa" or "en" or "az") _language = code;
    }

    // Persistence: %LOCALAPPDATA%\TAHA VPN 5G\language (plain text).
    public static string? LoadSaved()
    {
        try
        {
            var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TAHA VPN 5G", "language");
            if (!File.Exists(p)) return null;
            var code = File.ReadAllText(p).Trim();
            return code is "fa" or "en" or "az" ? code : null;
        }
        catch { return null; }
    }

    public static void Save(string code)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TAHA VPN 5G");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "language"), code);
        }
        catch { }
    }
}
