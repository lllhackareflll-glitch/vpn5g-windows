# vpn5g-ui.exe — native window launcher

`vpn5g.exe` is a local web server: it serves the embedded web UI on
`http://127.0.0.1:17890`. This launcher gives it a real desktop window
instead of a browser tab: it starts `vpn5g.exe` as a child process (with
`VPN5G_NO_BROWSER=1`, so no browser ever opens), waits until the UI answers
HTTP 200, then shows the UI inside a Microsoft Edge WebView2 control in a
normal resizable window ("TAHA VPN 5G").

Behaviour:

- Second launch brings the existing window to front (named mutex); it never
  starts a second tunnel.
- If the WebView2 runtime is missing, it shows a message box (Persian +
  English) with the download link for the Evergreen WebView2 runtime and
  exits without starting the tunnel. `VPN5G_UI_NO_MSGBOX=1` skips the box
  (used by the CI smoke test) and exits with code 3.
- Closing the window quits cleanly: POST `/api/quit`, wait up to 5 s for
  the child, terminate as fallback. If the child exits on its own (tray
  Quit, `/api/quit` from elsewhere), the window closes with it.
- `NewWindowRequested`: links to the local UI stay in the WebView2 window;
  external links (t.me, ads, buy pages) open in the system browser.
- User data folder: `%LOCALAPPDATA%\TAHA VPN 5G\WebView2`.

## Building locally (Windows, MSVC)

```powershell
nuget install Microsoft.Web.WebView2 -OutputDirectory packages
copy ..\icon.ico icon.ico
rc.exe /fo vpn5g-ui.res vpn5g-ui.rc
$sdk = Get-ChildItem packages\Microsoft.Web.WebView2* | Select-Object -First 1
cl.exe /nologo /EHsc /O2 /DUNICODE /D_UNICODE /I "$($sdk.FullName)\build\native\include" `
  vpn5g-ui.cpp vpn5g-ui.res `
  /link /SUBSYSTEM:WINDOWS /OUT:vpn5g-ui.exe `
  "$($sdk.FullName)\build\native\x64\WebView2LoaderStatic.lib" `
  user32.lib gdi32.lib shell32.lib winhttp.lib
```

CI does the same in `.github/workflows/build-windows.yml` (job `launcher`).
