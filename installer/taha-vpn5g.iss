; TAHA VPN 5G — Windows installer (Inno Setup 6, Persian + English).
;
; Built by CI (see .github/workflows/build-windows.yml, job "installer"):
;   1. the "build" job produces VPN5G-Windows-x64.zip and
;      VPN5G-Windows-x86.zip (vpn5g.exe + vpn5g-watchdog.exe +
;      Vpn5gWpf.exe + README-FA.md);
;   2. the "dotnet" job publishes the WPF app self-contained (NOT
;      single-file since 1.1.53) for win-x64 and win-x86;
;   3. the "installer" job builds nmhost.exe for both arches and stages
;      everything under installer/staging-x64/ and staging-x86/;
;   4. ISCC compiles this script TWICE, once per arch:
;      ISCC /DArch=x64 installer\taha-vpn5g.iss
;      ISCC /DArch=x86 installer\taha-vpn5g.iss
;      producing TAHA.VPN.5G.Setup.x64.exe and .x86.exe.
;
; v1.1.53: Eon-style real installed program — admin install
; (PrivilegesRequired=admin, like every other desktop VPN: the
; installer must be able to place files in Program Files and register
; the watchdog autostart), watchdog-supervised engine (a dedicated
; vpn5g-watchdog.exe started at login via an HKCU Run key, NOT a child
; of the UI — it survives the UI closing or crashing and restarts a
; dead engine), bundled server list embedded in the UI, fully async
; engine start, and BOTH x64 and x86 builds. Full TUN via Wintun is
; NOT in 1.1.53 (needs a signed driver + EV certificate); the tunnel
; is still the system proxy, owned by the engine under the watchdog.
; See ~/workspace/vpn5g-1.1.53-analysis.md.
;
; v1.1.52: 600 MB free-space pre-check, per-user install, SetupMutex.
; v1.1.51: orphaned 1.1.50 engine held the SetupMutex and the install
; wrote NOTHING (no uninstall key, no Control Panel entry).
;
; Install is admin (PrivilegesRequired=admin): files go to
; {autopf}\TAHA VPN 5G (Program Files, or Program Files (x86) for the
; 32-bit build), shortcuts to the per-user Desktop + Start Menu, the
; Chrome Native Messaging host is registered under HKCU, and the
; watchdog autostart goes to HKCU ...\Run. The uninstaller quits the
; running app first (POST /api/quit, then taskkill watchdog FIRST,
; then engine, then UI — killing the engine while the watchdog lives
; would make the watchdog restart it) and removes the Native
; Messaging registration and the Run key.
;
; Wizard page order: language selection dialog (startup) -> Welcome ->
; Guide page (read-only guide + must-tick checkbox) -> Install location
; -> Ready to Install -> Installing -> Finish. A footer with the website
; and Telegram-bot links (with icons) is shown on EVERY wizard page.
;
; The Native Messaging host manifest (com.taha97kh.vpn5g.json) is written
; by the Pascal code below at install time because it must contain the
; ABSOLUTE path of nmhost.exe. Its allowed_origins lists the extension's
; fixed id (derived from the extension's public key in manifest.json);
; if the extension key ever changes, ExtensionID here must change too.
;
; This file must stay UTF-8 with BOM so the Persian text survives.

#define AppVersion "1.1.56"
#define AppName "TAHA VPN 5G"
#define ExtensionID "piknplkcmlhcmpngpjobbcflldoeailb"
#ifndef Arch
  #define Arch "x64"
#endif

[Setup]
AppId={{8F3A2B1C-7D4E-4A9F-8C2D-1E5F6A7B8C9D}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=AREF KH
AppPublisherURL=https://t.me/VPN5G_IRBot
AppSupportURL=https://t.me/VPN5G_IRBot?start=support
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; 1.1.53: admin install, like every other desktop VPN (Eon and the
; rest ask for admin because a VPN installs system-level plumbing).
; Program Files (not %LOCALAPPDATA%) + the watchdog Run key + a
; machine-wide uninstall entry in Control Panel / Settings > Apps.
PrivilegesRequired=admin
#if Arch == "x64"
ArchitecturesAllowed=x64
; 64-bit mode: the app is amd64, and it makes {sys} the real
; System32 (where curl.exe lives — under WoW64 redirection a 32-bit
; setup would see SysWOW64, which has no curl.exe, and the graceful
; quit in [UninstallRun] would never run).
ArchitecturesInstallIn64BitMode=x64
#else
ArchitecturesAllowed=x86 x64
; 32-bit build: no 64-bit mode — {autopf} is Program Files (x86) on
; 64-bit Windows, Program Files on 32-bit Windows. {sys} is SysWOW64
; on 64-bit Windows, which DOES have curl.exe and taskkill.exe, so
; [UninstallRun] still works.
#endif
MinVersion=10.0
OutputDir=output
OutputBaseFilename=TAHA.VPN.5G.Setup.{#Arch}
SetupIconFile=..\icon.ico
UninstallDisplayIcon={app}\Vpn5gWpf.exe
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
; Refuse to install over a running copy: the app owns a named mutex
; (same name as the app's single-instance guard); setup tells the user
; to close the app first instead of failing on locked files.
; SetupMutex (NOT AppMutex): the installer must refuse to run while the
; app is running (it would replace a running exe), but the UNINSTALLER
; must NOT be blocked by it — AppMutex is also checked by the
; uninstaller, so with AppMutex the uninstaller aborts before
; [UninstallRun] can quit the app, and vpn5g.exe stays alive. The
; single-instance guard itself lives in the app (named mutex).
; A refused setup writes NOTHING — no uninstall key, no Control Panel
; entry — which is half of the 1.1.51 report ("setup ran, app never
; appeared in Programs"): an invisible orphaned vpn5g.exe from 1.1.50
; held this mutex. 1.1.53: a dead engine can no longer hold it — the
; watchdog owns the engine and restarts it, and the UI reaps windowless
; zombies — so a refusal now means a genuinely running app. The low-disk
; abort (InitializeSetup) is the same: no registration because setup
; never reached the install step. The portable ZIP (1.1.52) kills
; non-answering orphans on launch, so running it once unblocks the
; installer.
; 1.1.55: NO SetupMutex. It made setup REFUSE to install while the
; old app/engine was running, so an upgrade over a running old version
; silently never happened and the user kept seeing the old broken UI.
; PrepareToInstall below now closes the running app itself (watchdog
; first, then engine, then UI) and the install always proceeds.
VersionInfoVersion={#AppVersion}
VersionInfoDescription=TAHA VPN 5G — نصب‌کننده ویندوز
VersionInfoProductName={#AppName}

[Languages]
; Persian first, so it is the default when no locale matches.
; Inno Setup ships no Persian language file; the Farsi.isl below comes
; from the Inno Setup "Unofficial" translations (translated by Peyman
; Mohammadi, Inno Setup 6.5.0+) and is kept in this repo at
; installer/Languages/Persian.isl (attribution header kept).
Name: "fa"; MessagesFile: "Languages\Persian.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

; Wizard strings. The fa. entries are the Persian overrides, the en.
; entries the English ones (the unprefixed compiler defaults are not
; used for these keys, so both languages are spelled out here).
[Messages]
fa.SetupAppTitle=نصب — %1
en.SetupAppTitle=Setup — %1
fa.SetupWindowTitle=نصب — %1
en.SetupWindowTitle=Setup — %1
fa.UninstallAppTitle=حذف — %1
en.UninstallAppTitle=Uninstall — %1
fa.UninstallWindowTitle=حذف — %1
en.UninstallWindowTitle=Uninstall — %1
fa.WelcomeLabel1=به جادوگر نصب [name] خوش آمدید
en.WelcomeLabel1=Welcome to the [name] Setup Wizard
fa.WelcomeLabel2=[name] فیلترشکن سریع و امن شماست؛ با یک کلیک به سریع‌ترین سرور وصل می‌شوید. برنامه در پنجره‌ی خودش باز می‌شود و نیازی به مرورگر ندارد.%n%nتوصیه می‌شود پیش از ادامه، همه‌ی برنامه‌های دیگر را ببندید.
en.WelcomeLabel2=[name] is your fast and secure VPN; connect to the fastest server with one click. The app opens in its own window and needs no browser.%n%nIt is recommended that you close all other applications before continuing.
fa.ClickNext=برای ادامه «بعدی» را بزنید؛ برای بازگشت «بازگشت» را بزنید.
en.ClickNext=Click Next to continue, or Back to return to the previous page.
fa.ClickInstall=برای ادامه‌ی نصب «نصب» را بزنید؛ برای بازبینی یا تغییر تنظیمات «بازگشت» را بزنید.
en.ClickInstall=Click Install to continue with the installation, or click Back if you want to review or change any settings.
fa.ClickFinish=برای خروج از نصب «پایان» را بزنید.
en.ClickFinish=Click Finish to exit Setup.
fa.FinishedHeadingLabel=تکمیل جادوگر نصب [name]
en.FinishedHeadingLabel=Completing the [name] Setup Wizard
fa.FinishedLabel=نصب [name] روی رایانه‌ی شما کامل شد.%n%nکانال: @VPNCRACKNET — ربات: @VPN5G_IRBot%nسازنده: Aref Kh%n%nبرای شروع، روی آیکون برنامه در دسکتاپ یا منوی شروع کلیک کنید؛ برنامه در پنجره‌ی خودش باز می‌شود.
en.FinishedLabel=Setup has finished installing [name] on your computer.%n%nChannel: @VPNCRACKNET — Bot: @VPN5G_IRBot%nMade by: Aref Kh%n%nTo start, click the app icon on the Desktop or in the Start Menu; the app opens in its own window.
fa.SelectDirTitle=انتخاب محل نصب
en.SelectDirTitle=Select Destination Location
fa.SelectDirLabel3=برنامه‌ی [name] در پوشه‌ی زیر نصب می‌شود؛ نصب به دسترسی مدیر (ادمین) نیاز دارد، مثل همه‌ی فیلترشکن‌های کامپیوتری.%n%nبرای ادامه «بعدی» را بزنید؛ برای انتخاب پوشه‌ای دیگر «مرور» را بزنید.
en.SelectDirLabel3=Setup will install [name] into the following folder. The install needs administrator rights, like every desktop VPN.%n%nTo continue, click Next. If you would like to select a different folder, click Browse.
fa.SelectDirBrowseLabel=برای ادامه «بعدی» را بزنید. برای انتخاب پوشه‌ای دیگر «مرور» را بزنید.
en.SelectDirBrowseLabel=To continue, click Next. If you would like to select a different folder, click Browse.
fa.DiskSpaceMBLabel=حداقل [mb] مگابایت فضای خالی لازم است.
en.DiskSpaceMBLabel=At least [mb] MB of free disk space is required.
fa.ReadyLabel1=آماده‌ی نصب%n%nبا زدن «نصب»، برنامه در پوشه‌ی انتخاب‌شده نصب می‌شود و میانبر آن در منوی شروع و روی دسکتاپ ساخته می‌شود.
en.ReadyLabel1=Ready to Install%n%nSetup is now ready to begin installing [name] on your computer. Click Install to continue with the installation, or click Back if you want to review or change any settings.
fa.ButtonBack=بازگشت
en.ButtonBack=&Back
fa.ButtonNext=بعدی
en.ButtonNext=&Next >
fa.ButtonInstall=نصب
en.ButtonInstall=&Install
fa.ButtonFinish=پایان
en.ButtonFinish=&Finish
fa.ButtonCancel=لغو
en.ButtonCancel=Cancel
fa.ButtonBrowse=مرور
en.ButtonBrowse=&Browse...
fa.ButtonYes=بله
en.ButtonYes=&Yes
fa.ButtonNo=خیر
en.ButtonNo=&No
fa.ButtonOK=تأیید
en.ButtonOK=OK
fa.ConfirmUninstall=آیا مطمئن هستید که می‌خواهید %1 و همه‌ی اجزای آن را کاملاً حذف کنید؟
en.ConfirmUninstall=Are you sure you want to completely remove %1 and all of its components?
fa.UninstallStatusLabel=لطفاً صبر کنید تا برنامه‌ی حذف، %1 را از رایانه‌ی شما حذف کند.
en.UninstallStatusLabel=Please wait while Setup removes %1 from your computer.
fa.StatusExtractFiles=در حال استخراج فایل‌ها…
en.StatusExtractFiles=Extracting files...

[CustomMessages]
fa.DesktopIcon=ایجاد میانبر روی دسکتاپ
en.DesktopIcon=Create a &desktop icon
fa.AdditionalIcons=آیکون‌های اضافی
en.AdditionalIcons=Additional icons:
fa.GuidePageTitle=راهنمای نصب و شروع
en.GuidePageTitle=Quick start guide
fa.GuidePageDescription=قبل از نصب، این راهنما را بخوانید.
en.GuidePageDescription=Please read this guide before installing.
fa.GuideCheck=راهنما را خواندم و متوجه شدم
en.GuideCheck=I have read and understood the guide
fa.GuideCheckFirst=اول تیک «راهنما را خواندم و متوجه شدم» را بزنید.
en.GuideCheckFirst=Please tick “I have read and understood the guide” first.
fa.GuideText=راهنمای نصب و شروع — TAHA VPN 5G%n%n۱) بعد از نصب، برنامه را از میانبر دسکتاپ یا منوی شروع باز کنید.%n%n۲) لیست سرورها از همان لحظه‌ی اول داخل برنامه است و بلافاصله نمایش داده می‌شود؛ بعد در پس‌زمینه بروز می‌شود. دیگر صفحه‌ی خالی نمی‌بینید.%n%n۳) از تب «سرورها» یک سرور انتخاب کنید و دکمه‌ی اتصال را بزنید. اگر یک سرور وصل نشد، سرور دیگری را امتحان کنید.%n%n۴) برای خرید اشتراک یا پشتیبانی، به ربات تلگرام @VPN5G_IRBot مراجعه کنید؛ اخبار و اطلاعیه‌ها در کانال @VPNCRACKNET منتشر می‌شود.%n%n۵) تونل تا زمانی که برنامه باز است برقرار می‌ماند. بستن پنجره برنامه را کامل می‌بندد و تونل قطع می‌شود؛ پس برای اینکه وصل بمانید پنجره را باز نگه دارید. از آیکون کنار ساعت ویندوز هم می‌توانید وصل/قطع کنید، پنجره را باز کنید یا خارج شوید.%n%n۶) چیزی اضافه لازم نیست نصب کنید: نه WebView2، نه مرورگر. این برنامه کاملاً مستقل است و همه‌چیز داخل خودش است.
en.GuideText=Quick start guide — TAHA VPN 5G%n%n1) After installing, open the app from the Desktop shortcut or the Start Menu.%n%n2) The server list is built into the app and shows immediately on first launch, then refreshes in the background. You will never see an empty list.%n%n3) Pick a server from the "Servers" tab and press Connect. If one server does not connect, try another.%n%n4) To buy a subscription or get support, use the Telegram bot @VPN5G_IRBot; news is posted on the channel @VPNCRACKNET.%n%n5) The tunnel stays up while the app is open. Closing the window quits the app and disconnects the tunnel, so keep the window open to stay connected. The tray icon next to the clock lets you connect/disconnect, open the window, or quit.%n%n6) Nothing extra needs installing: no WebView2, no browser. The app is fully self-contained.

[Tasks]
Name: "desktopicon"; Description: "{cm:DesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkedonce

[Files]
; 1.1.53: per-arch staging dir (staging-x64 / staging-x86), set by the
; /DArch define. Everything staged there ships: vpn5g.exe,
; vpn5g-watchdog.exe (owns and restarts the engine), the whole WPF
; publish directory (NOT single-file anymore — all DLLs + the .NET
; runtime files), nmhost.exe, README-FA.md, icon.ico.
Source: "staging-{#Arch}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; 1.1.50: the tray icon loads a loose icon.ico next to the exe
; (GetTrayIcon), so it must ship with the app — not just as the
; embedded assembly icon.
Source: "staging-{#Arch}\icon.ico"; DestDir: "{app}"; Flags: ignoreversion
; Footer icons (extracted at setup time, shown on every wizard page).
Source: "icons\telegram.png"; DestDir: "{tmp}"; Flags: dontcopy
Source: "icons\globe.png"; DestDir: "{tmp}"; Flags: dontcopy

[Icons]
Name: "{autoprograms}\{#AppName}\{#AppName}"; Filename: "{app}\Vpn5gWpf.exe"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\Vpn5gWpf.exe"; Tasks: desktopicon
Name: "{autoprograms}\{#AppName}\حذف {#AppName}"; Filename: "{uninstallexe}"

[Registry]
; Chrome Native Messaging host registration (per-user). The value is the
; absolute path of the host manifest, written by the Pascal code below.
Root: HKCU; Subkey: "Software\Google\Chrome\NativeMessagingHosts\com.taha97kh.vpn5g"; ValueType: string; ValueName: ""; ValueData: "{app}\com.taha97kh.vpn5g.json"; Flags: uninsdeletekey
; 1.1.53: watchdog autostart at login — the supervisor that owns the
; engine, independent of the UI. The UI also starts it if it is
; missing, so a deleted Run value is not fatal; the uninstaller
; removes it (uninsdeletevalue).
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "TAHA VPN 5G Watchdog"; ValueData: """{app}\vpn5g-watchdog.exe"""; Flags: uninsdeletevalue

[Run]
Filename: "{app}\Vpn5gWpf.exe"; Description: "اجرای {#AppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; 1) Ask the running app to disconnect the tunnel and exit cleanly
;    (loopback-only endpoint; fails silently when the app is not running).
Filename: "{sys}\curl.exe"; Parameters: "-s -m 5 -X POST http://127.0.0.1:17890/api/quit"; Flags: runhidden skipifdoesntexist
; 2) Fallbacks: make sure no tunnel process survives the uninstall.
;    ORDER MATTERS in 1.1.53: kill the WATCHDOG first — killing the
;    engine while the watchdog lives makes the watchdog restart it,
;    which is exactly the old orphan loop. Then the engine, then the UI.
Filename: "{sys}\taskkill.exe"; Parameters: "/F /T /IM vpn5g-watchdog.exe"; Flags: runhidden
Filename: "{sys}\taskkill.exe"; Parameters: "/F /T /IM vpn5g.exe"; Flags: runhidden
Filename: "{sys}\taskkill.exe"; Parameters: "/F /T /IM Vpn5gWpf.exe"; Flags: runhidden
Filename: "{sys}\taskkill.exe"; Parameters: "/F /T /IM nmhost.exe"; Flags: runhidden

[UninstallDelete]
Type: files; Name: "{app}\com.taha97kh.vpn5g.json"
; 1.1.56: leftovers from older installs/upgrades are not in the
; uninstall log (Aref: D:\TAHA VPN 5G kept a folder full of DLLs after
; uninstall). The Pascal code below deletes the WHOLE install tree in
; usPostUninstall when it is provably ours (folder named
; "TAHA VPN 5G" or carrying our marker file); these entries sweep the
; known generated files even when the folder name was customised.
Type: files; Name: "{app}\ui-status.json"
Type: files; Name: "{app}\ui-status.log.jsonl"

[Code]
const
  NMHostName = 'com.taha97kh.vpn5g';
  ExtensionID = '{#ExtensionID}';
  WebsiteURL = 'https://vpn5g.surge.sh';
  BotURL = 'https://t.me/VPN5G_IRBot';

var
  GuidePage: TWizardPage;
  GuideMemo: TNewMemo;
  GuideCheck: TNewCheckBox;
  FooterWebsiteImage: TBitmapImage;
  FooterWebsiteLabel: TLabel;
  FooterBotImage: TBitmapImage;
  FooterBotLabel: TLabel;

function IsPersian(): Boolean;
begin
  Result := ActiveLanguage() = 'fa';
end;

{ 1.1.52: fail LOUDLY on low disk instead of dying silently. Inno's own
  space check aborts setup before anything is installed — including the
  uninstall registry key — so a nearly-full drive leaves NO Control Panel
  entry and the user only sees "no servers / app not in Programs" (the
  1.1.51 report: setup ran, nothing registered). This pre-check names
  the drive, the megabytes needed (600 MB: ~250 MB installed + headroom
  for the %TEMP% extraction of the setup itself) and the megabytes
  actually free. In silent mode there is nobody to read a dialog, so
  abort without one (non-zero exit code). 1.1.53: the WPF publish is no
  longer single-file, so the old ~170 MB first-run extraction is gone —
  the 600 MB bar is now generous headroom, kept unchanged. }
function InitializeSetup(): Boolean;
var
  FreeSpace, TotalSpace: Int64;
  Drive: String;
  FreeMB: Int64;
begin
  Result := True;
  Drive := ExpandConstant('{sd}');
  { 1.1.52: GetSpaceOnDisk64 (not GetSpaceOnDisk) — the 64-bit variant
    takes (Path, var Free, Total: Int64) and returns BYTES; the older
    GetSpaceOnDisk takes an extra InMegabytes flag and Cardinal outs.
    Inno's Pascal Script has no Integer64 type (ISCC: "Unknown type
    'Integer64'"). }
  if GetSpaceOnDisk64(Drive, FreeSpace, TotalSpace) then
  begin
    FreeMB := FreeSpace div (1024 * 1024);
    if FreeMB < 600 then
    begin
      if not WizardSilent() then
      begin
        if IsPersian() then
          MsgBox('فضای خالی دیسک کافی نیست.' + #13#10 +
            'برای نصب TAHA VPN 5G حداقل ۶۰۰ مگابایت فضای خالی روی درایو ' + Drive + ' لازم است؛ فعلاً ' + IntToStr(FreeMB) + ' مگابایت خالی است.' + #13#10 +
            'لطفاً مقداری فضا آزاد کنید و دوباره نصب کنید.',
            mbError, MB_OK)
        else
          MsgBox('Not enough free disk space.' + #13#10 +
            'Installing TAHA VPN 5G needs at least 600 MB free on drive ' + Drive + '; only ' + IntToStr(FreeMB) + ' MB is free right now.' + #13#10 +
            'Please free some space and run setup again.',
            mbError, MB_OK);
      end;
      Result := False;
    end;
  end;
end;

{ Open a URL in the system browser. }
procedure OpenLink(URL: String);
var
  ResultCode: Integer;
begin
  ShellExec('open', URL, '', '', SW_SHOWNORMAL, ewNoWait, ResultCode);
end;

procedure FooterWebsiteClick(Sender: TObject);
begin
  OpenLink(WebsiteURL);
end;

procedure FooterBotClick(Sender: TObject);
begin
  OpenLink(BotURL);
end;

{ Load an icon image defensively: a bad image must never break the
  wizard — the link label still works without its icon. }
procedure LoadFooterIcon(var Image: TBitmapImage; const FileName: String);
var
  Path: String;
begin
  try
    Path := ExpandConstant('{tmp}\' + FileName);
    ExtractTemporaryFile(FileName);
    Image.Bitmap.LoadFromFile(Path);
  except
    Image.Visible := False;
  end;
end;

{ Footer on EVERY wizard page: two clickable links with their own icons,
  built once in InitializeWizard on the WizardForm so they persist
  across pages. Layout: [globe icon] vpn5g.surge.sh   [plane icon]
  t.me/VPN5G_IRBot — right-aligned when Persian is active, left-aligned
  in English. The notebook is shrunk by 32 px so page content never
  slides under the footer. }
procedure BuildFooter();
var
  FooterTop, IconSize, Gap, RightEdge, X: Integer;
  IsFa: Boolean;
begin
  IconSize := 20;
  Gap := 6;
  IsFa := IsPersian();

  WizardForm.InnerNotebook.Height := WizardForm.InnerNotebook.Height - 32;
  WizardForm.OuterNotebook.Height := WizardForm.OuterNotebook.Height - 32;
  FooterTop := WizardForm.Bevel1.Top - 30;

  FooterWebsiteImage := TBitmapImage.Create(WizardForm);
  FooterWebsiteImage.Parent := WizardForm;
  FooterWebsiteImage.Top := FooterTop + 4;
  FooterWebsiteImage.Width := IconSize;
  FooterWebsiteImage.Height := IconSize;
  FooterWebsiteImage.Stretch := True;
  FooterWebsiteImage.Cursor := crHand;
  FooterWebsiteImage.OnClick := @FooterWebsiteClick;

  FooterWebsiteLabel := TLabel.Create(WizardForm);
  FooterWebsiteLabel.Parent := WizardForm;
  FooterWebsiteLabel.Top := FooterTop + 6;
  FooterWebsiteLabel.Caption := 'vpn5g.surge.sh';
  FooterWebsiteLabel.Font.Color := clBlue;
  FooterWebsiteLabel.Font.Style := [fsUnderline];
  FooterWebsiteLabel.Cursor := crHand;
  FooterWebsiteLabel.OnClick := @FooterWebsiteClick;
  FooterWebsiteLabel.AutoSize := True;

  FooterBotImage := TBitmapImage.Create(WizardForm);
  FooterBotImage.Parent := WizardForm;
  FooterBotImage.Top := FooterTop + 4;
  FooterBotImage.Width := IconSize;
  FooterBotImage.Height := IconSize;
  FooterBotImage.Stretch := True;
  FooterBotImage.Cursor := crHand;
  FooterBotImage.OnClick := @FooterBotClick;

  FooterBotLabel := TLabel.Create(WizardForm);
  FooterBotLabel.Parent := WizardForm;
  FooterBotLabel.Top := FooterTop + 6;
  FooterBotLabel.Caption := 't.me/VPN5G_IRBot';
  FooterBotLabel.Font.Color := clBlue;
  FooterBotLabel.Font.Style := [fsUnderline];
  FooterBotLabel.Cursor := crHand;
  FooterBotLabel.OnClick := @FooterBotClick;
  FooterBotLabel.AutoSize := True;

  LoadFooterIcon(FooterWebsiteImage, 'icons\globe.png');
  LoadFooterIcon(FooterBotImage, 'icons\telegram.png');

  { Lay out from the outer edge inward. In Persian the website item sits
    at the right, the bot item to its left; in English it is mirrored. }
  if IsFa then
  begin
    RightEdge := WizardForm.ClientWidth - 12;
    FooterWebsiteLabel.Left := RightEdge - FooterWebsiteLabel.Width;
    FooterWebsiteImage.Left := FooterWebsiteLabel.Left - Gap - IconSize;
    X := FooterWebsiteImage.Left - 24;
    FooterBotLabel.Left := X - FooterBotLabel.Width;
    FooterBotImage.Left := FooterBotLabel.Left - Gap - IconSize;
  end
  else
  begin
    X := 12;
    FooterWebsiteImage.Left := X;
    FooterWebsiteLabel.Left := X + IconSize + Gap;
    X := FooterWebsiteLabel.Left + FooterWebsiteLabel.Width + 24;
    FooterBotImage.Left := X;
    FooterBotLabel.Left := X + IconSize + Gap;
  end;
end;

{ Guide page: created right after Welcome (wpWelcome), so the wizard
  order is language -> welcome -> guide (+tick) -> location -> ready
  -> install -> finish. The memo is read-only; Next is blocked until
  the checkbox is ticked (see NextButtonClick). }
procedure BuildGuidePage();
begin
  GuidePage := CreateCustomPage(wpWelcome, ExpandConstant('{cm:GuidePageTitle}'), ExpandConstant('{cm:GuidePageDescription}'));

  GuideMemo := TNewMemo.Create(WizardForm);
  GuideMemo.Parent := GuidePage.Surface;
  GuideMemo.Left := 0;
  GuideMemo.Top := 0;
  GuideMemo.Width := GuidePage.SurfaceWidth;
  GuideMemo.Height := GuidePage.SurfaceHeight - 36;
  GuideMemo.ReadOnly := True;
  GuideMemo.Anchors := [akLeft, akTop, akRight, akBottom];
  GuideMemo.WordWrap := True;
  GuideMemo.ScrollBars := ssVertical;
  GuideMemo.Text := ExpandConstant('{cm:GuideText}');

  GuideCheck := TNewCheckBox.Create(WizardForm);
  GuideCheck.Parent := GuidePage.Surface;
  GuideCheck.Left := 0;
  GuideCheck.Top := GuidePage.SurfaceHeight - 28;
  GuideCheck.Width := GuidePage.SurfaceWidth;
  GuideCheck.Anchors := [akLeft, akRight, akBottom];
  GuideCheck.Caption := ExpandConstant('{cm:GuideCheck}');
end;

procedure InitializeWizard();
begin
  { Footer FIRST: it shrinks the wizard notebook by 32 px. The guide
    page must be built after that shrink, otherwise the checkbox placed
    at SurfaceHeight-28 ends up below the visible page (v2.3.0 bug:
    the tick box was invisible while Next stayed blocked on it, so the
    install could not continue). Anchors keep both controls correct if
    the surface is ever resized again. }
  BuildFooter();
  BuildGuidePage();
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  { In silent mode there is nobody to tick the box or click OK:
    the MsgBox below hung the silent install forever (run #15).
    WizardSilent() skips the gate entirely for /VERYSILENT installs. }
  if (not WizardSilent()) and (CurPageID = GuidePage.ID) and (not GuideCheck.Checked) then
  begin
    MsgBox(ExpandConstant('{cm:GuideCheckFirst}'), mbInformation, MB_OK);
    Result := False;
  end;
end;

{ Write the Native Messaging host manifest. It must contain the absolute
  path of nmhost.exe, which is only known at install time (the app
  folder). The description stays in English on purpose: the manifest
  is not user-visible UI, and ASCII avoids any encoding risk. }
procedure WriteNMHostManifest();
var
  ManifestPath, ExePath, Json: String;
begin
  ManifestPath := ExpandConstant('{app}\') + NMHostName + '.json';
  ExePath := ExpandConstant('{app}\nmhost.exe');
  StringChangeEx(ExePath, '\', '\\', True);
  Json := '{' + #13#10 +
    '  "name": "' + NMHostName + '",' + #13#10 +
    '  "description": "TAHA VPN 5G native messaging host",' + #13#10 +
    '  "path": "' + ExePath + '",' + #13#10 +
    '  "type": "stdio",' + #13#10 +
    '  "allowed_origins": ["chrome-extension://' + ExtensionID + '/"]' + #13#10 +
    '}';
  SaveStringToFile(ManifestPath, Json, False);
end;

{ 1.1.55: close any running copy before installing, in watchdog ->
  engine -> UI order (killing the engine while the watchdog lives
  makes it restart the engine). Upgrading over a running old version
  must replace it, never refuse and never leave the old UI in front. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\curl.exe'),
    '-s -m 5 -X POST http://127.0.0.1:17890/api/quit',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM vpn5g-watchdog.exe',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM vpn5g.exe',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM Vpn5gWpf.exe',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(1000);
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    WriteNMHostManifest();
    { Marker proving this folder is ours, so the uninstaller may delete
      the whole tree (see IsOurInstallDir). }
    SaveStringToFile(ExpandConstant('{app}\.taha-vpn5g-install'),
      'TAHA VPN 5G {#AppVersion}', False);
  end;
end;

{ ---- 1.1.56: complete uninstall -------------------------------------
  Aref uninstalled and D:\TAHA VPN 5G stayed behind full of DLLs: Inno
  only removes files recorded in its uninstall log, so anything an
  older version/upgrade left there (or a locked file) survived. The
  uninstaller now, in order: quits + kills watchdog/engine/UI/nmhost
  ([UninstallRun] + StopEverything below), stops/deletes any service
  of ours, restores the system proxy if it still points at our local
  inbound, removes shortcuts and per-user app data, and finally
  deletes the entire install directory including leftover DLLs. }

procedure StopEverything();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\curl.exe'),
    '-s -m 5 -X POST http://127.0.0.1:17890/api/quit',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  { Watchdog FIRST, or it restarts the engine we are about to kill. }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM vpn5g-watchdog.exe',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM vpn5g.exe',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM Vpn5gWpf.exe',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM nmhost.exe',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  { No Windows service ships today (the watchdog is a user-session
    process), but remove one if an older/future build registered it. }
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop "TAHA VPN 5G"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\sc.exe'), 'delete "TAHA VPN 5G"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop vpn5g',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\sc.exe'), 'delete vpn5g',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(1000);
end;

{ Restore the system proxy ONLY if it still points at our inbound
  (127.0.0.1:10809) — never touch a proxy the user set themselves. }
procedure RestoreSystemProxy();
var
  Server: String;
begin
  if RegQueryStringValue(HKCU,
       'Software\Microsoft\Windows\CurrentVersion\Internet Settings',
       'ProxyServer', Server) then
  begin
    if Server = '127.0.0.1:10809' then
    begin
      RegWriteDWordValue(HKCU,
        'Software\Microsoft\Windows\CurrentVersion\Internet Settings',
        'ProxyEnable', 0);
      RegDeleteValue(HKCU,
        'Software\Microsoft\Windows\CurrentVersion\Internet Settings',
        'ProxyServer');
    end;
  end;
end;

{ The install tree may be deleted wholesale only when it is provably
  ours: the folder is named "TAHA VPN 5G" (default and Aref's
  D:\TAHA VPN 5G alike) or it carries our marker file. A custom folder
  with another name could be shared with other programs, so there we
  leave the folder itself to Inno's logged-file removal. }
function IsOurInstallDir(Dir: String): Boolean;
begin
  Result := (Length(Dir) > 3) and
    ((CompareText(ExtractFileName(RemoveBackslashUnlessRoot(Dir)),
        'TAHA VPN 5G') = 0) or
     FileExists(Dir + '\.taha-vpn5g-install'));
end;

procedure DeleteTreeWithRetry(Dir: String);
var
  I: Integer;
begin
  for I := 1 to 5 do
  begin
    if not DirExists(Dir) then
      Exit;
    DelTree(Dir, True, True, True);
    if not DirExists(Dir) then
      Exit;
    Sleep(1000);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AppDir: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopEverything();
    RestoreSystemProxy();
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    { Shortcuts (Inno removes the ones it created; sweep any it did
      not, e.g. a desktop icon from an install where the task was on). }
    DeleteFile(ExpandConstant('{autodesktop}\{#AppName}.lnk'));
    DeleteFile(ExpandConstant('{userdesktop}\{#AppName}.lnk'));
    DeleteTreeWithRetry(ExpandConstant('{autoprograms}\{#AppName}'));
    DeleteTreeWithRetry(ExpandConstant('{userprograms}\{#AppName}'));
    { Per-user app data: cache, logs, settings — complete removal. }
    DeleteTreeWithRetry(ExpandConstant('{localappdata}\{#AppName}'));
    DeleteTreeWithRetry(ExpandConstant('{userappdata}\{#AppName}'));
    { The whole install directory, leftover DLLs included. }
    AppDir := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
    if IsOurInstallDir(AppDir) then
      DeleteTreeWithRetry(AppDir);
  end;
end;
