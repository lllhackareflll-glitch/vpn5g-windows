# VPN 5G — WPF desktop app (v1.1.47)

Native .NET 8 WPF replacement for the old WebView2 launcher (`launcher/vpn5g-ui.cpp`).
The Go tunnel engine (`vpn5g.exe` + `xray.exe`) is unchanged: this app starts it
as a child process and drives it through the same local HTTP API the web UI
uses (`http://127.0.0.1:17890`). No WebView2, no browser, no extra install —
the published exe is self-contained single-file for win-x64.

## Screens (mirror the Android app v1.1.41)

- **خانه** — big power button, live connection state + speed (polled every 1 s
  from `/api/status`; the displayed state always comes from the daemon, never
  a stale local flag), free-session countdown, unlimited note for subscribers.
- **سرورها** — server list from `/api/servers`, grouped into free servers and
  locked (VIP) servers shown as a teaser (tap a locked row → VIP note with
  the bot link). Search box filters by name/country/protocol. The list is
  **merged, never replaced**: a failed/partial fetch keeps the stored list,
  and the list is persisted to `%LOCALAPPDATA%\TAHA VPN 5G\servers-cache.json`
  so the window opens instantly from cache. Gift-code box (same
  `/api/redeem` endpoint; the premium tab's redeem box is for bought codes).
- **ویژه** — subscription status + volume (GB) bar from `/api/subscription`,
  plan list from `/api/plans` (buy → bot link), redeem box for bought codes.
- **حساب** — email/password login / signup / password recovery
  (`/api/auth/*`), session totals from `/api/stats`, profile links from the
  public app_config (`profile_links`, fail-open) + the three fixed links
  (website / bot / channel).
- **تنظیمات** — auto-start toggle (HKCU `Run` key `TAHA VPN 5G`), update
  check button, about, open-app-folder.

## Behaviour rules (hard-won Android lessons, carried over)

- **Manual disconnect sticks**: `UserDisconnectAsync` sets the stick flag
  synchronously; the tray connect refuses within 5 s of a manual disconnect
  and no watchdog ever reconnects on its own.
- **Switch fallback**: connecting to a new server that fails retries once
  with the last working server and says so.
- **Ad gate**: a free connect that returns `ad_required` opens the modeless
  `AdWindow` (countdown 1–20 s from the API); on finish it posts
  `/api/ads/viewed` and retries the pending connect. Closing early cancels
  the connect. A tap on the ad link records `/api/ads/click` and never ends
  the countdown.
- **Update flow**: banner from `/api/update/check` (60 s periodic, no force;
  force=1 only for the manual settings button); download → 500 ms status
  polling → on `downloaded` the button becomes «نصب بروزرسانی» → apply →
  the window closes after 1 s so the updater can replace `Vpn5gWpf.exe`.
  The Go updater (update.go) waits for / force-kills `Vpn5gWpf.exe` and
  restarts it if present, else `vpn5g.exe`.
- **Tray**: the WPF app owns the tray (WinForms `NotifyIcon`, menu
  اتصال / قطع اتصال / باز کردن برنامه / خروج); the engine is started with
  `VPN5G_NO_TRAY=1` so there is exactly one icon. Tray connect respects the
  ad gate (shows the window + ad dialog); failures show the window with the
  error, never silently.
- **Close = quit**: closing the window posts `/api/quit` (only if this app
  started the engine) and exits after 800 ms. If the engine was already
  running when the app started, closing does not quit it.
- **Single instance**: named mutex `TAHA VPN 5G WPF Single Instance`;
  a second launch brings the existing window forward.

## Design system (App.xaml)

Neumorphic light theme (bg #E6EAF0, light shadow #FFFFFF, dark shadow
#A9B1C6, accent teal #0F766E, gold #B9975B). Styles: `NeuButtonStyle`,
`NeuPrimaryButtonStyle`, `NeuGoldButtonStyle`, `NeuGhostButtonStyle`,
`NeuCardStyle`, `NeuTabItemStyle` / `NeuTabControlStyle`,
`NeuServerRowStyle`, `NeuTextBoxStyle` / `NeuPasswordBoxStyle`,
`NeuToggleStyle`, `NeuProgressBarStyle`, `PowerButtonStyle` (128 px round),
`LinkButtonStyle`.

Animations (all RenderTransform scale/translate + DropShadowEffect opacity
only — render-thread composited, never ShadowDepth/BlurRadius/Color):
hover scale 1.04–1.06 + shadow opacity up, press scale 0.95–0.97 +
shadows collapse, server rows lift Y −2 on hover, tabs scale 1.05 with an
accent underline when selected. Uniform timing: **150 ms in / 180 ms out
(press 80 ms), CubicEase EaseOut**. Entry: staggered fade + rise
(400 ms, 100 ms apart). WPF has no true 3D tilt for 2D controls — the
"3D lift" is scale + translate + shadow growth, the standard WPF
approximation.

## Build

```powershell
dotnet publish dotnet-ui/Vpn5gWpf/Vpn5gWpf.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

Output is a single `Vpn5gWpf.exe` (~150 MB self-contained). CI does this in
the `dotnet` job of `.github/workflows/build-windows.yml` and uploads the
artifact `vpn5g-wpf`; the installer job ships it as the main entry.
`icon.ico` (repo root) is linked as the application icon.

## Files

- `Vpn5gWpf.csproj` — net8.0-windows, UseWPF + UseWindowsForms, Version 1.1.47.
- `App.xaml` / `App.xaml.cs` — design system, single-instance mutex, fa-IR culture.
- `ApiClient.cs` — HttpClient + all DTOs (ServerDto implements INotifyPropertyChanged).
- `MainWindow.xaml` / `MainWindow.xaml.cs` — the five tabs, engine lifecycle, polling, connect/fallback, merge, ads, auth, update, tray, close.
- `AdWindow.xaml` / `AdWindow.xaml.cs` — interstitial ad countdown dialog.
