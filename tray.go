//go:build windows

package main

import (
	"log"
	"os"
	"os/exec"
	"path/filepath"

	"github.com/getlantern/systray"
)

// openAppWindow opens the app's own window (Vpn5gWpf.exe, the native
// WPF app since v2.3.0) when it sits next to this exe; otherwise it
// falls back to the browser. The WPF app brings the running window to
// front when the app is already up, so this never starts a second
// tunnel. (The old WebView2 launcher vpn5g-ui.exe is no longer shipped.)
func openAppWindow() {
	if exe, err := os.Executable(); err == nil {
		ui := filepath.Join(filepath.Dir(exe), "Vpn5gWpf.exe")
		if _, err := os.Stat(ui); err == nil {
			_ = exec.Command(ui).Start()
			return
		}
	}
	_ = openBrowser("http://127.0.0.1:17890")
}

// tray.go — the Windows system tray (v2.0.0). No console window anymore
// (the binary is built with -H=windowsgui); the tray is the app's face
// when the browser UI is closed: connect/disconnect, open the UI, quit.
// The icon is the transparent 512 shield artwork converted to .ico and
// embedded at build time (icon.ico, generated from the Android artwork).

func runTray(conn *connection, onQuit func()) chan struct{} {
	quit := make(chan struct{})
	go func() {
		systray.Run(func() {
			systray.SetIcon(trayIcon)
			systray.SetTitle("VPN 5G")
			systray.SetTooltip("VPN 5G — 4ref.ai")
			mConnect := systray.AddMenuItem("اتصال", "Connect to the fastest server")
			mDisconnect := systray.AddMenuItem("قطع اتصال", "Disconnect")
			mOpen := systray.AddMenuItem("باز کردن برنامه", "Open the VPN 5G window")
			systray.AddSeparator()
			mQuit := systray.AddMenuItem("خروج", "Quit VPN 5G")
			go func() {
				for {
					select {
					case <-mConnect.ClickedCh:
						// The forced-ad rule applies here too: when an ad
						// is due, open the app window so the user sees
						// the interstitial and connects from there. The
						// tray never bypasses the ad.
						if ad := pickAd(subCache.get()); ad != nil {
							openAppWindow()
							continue
						}
						adGate.noteUserConnectAttempt()
						if err := conn.connect("", true); err != nil {
							log.Printf("tray connect: %v", err)
						}
					case <-mDisconnect.ClickedCh:
						conn.disconnect()
					case <-mOpen.ClickedCh:
						openAppWindow()
					case <-mQuit.ClickedCh:
						systray.Quit()
						onQuit()
						return
					case <-quit:
						return
					}
				}
			}()
		}, func() {
			close(quit)
		})
	}()
	return quit
}
