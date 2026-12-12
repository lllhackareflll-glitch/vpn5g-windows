//go:build windows

// vpn5g-watchdog — user-session supervisor for the VPN5G engine.
//
// Eon-style supervision, adapted to this app: the tunnel is a per-user
// system proxy (proxy_windows.go writes HKCU), so the engine MUST run in
// the user session — a SYSTEM service in session 0 cannot set the
// logged-in user's proxy. The watchdog therefore runs in the user
// session (started at login via the installer's Run key, and by the UI
// if it is missing), detached from the UI: it survives the UI closing
// or crashing, owns vpn5g.exe, health-checks it, and restarts it.
//
// Single-instance is enforced by the WATCHDOG's own mutex. If the
// watchdog dies, Windows releases the mutex — there is no dead-holder
// failure mode (the 1.1.50/1.1.51 orphan: a live engine holding the
// single-instance mutex while its HTTP server was dead). Only the
// watchdog ever starts the engine, and before starting it kills any
// non-answering vpn5g.exe, so a dead engine can never block a new one.
//
// Exit-code contract with the engine (api.go: POST /api/quit exits 0):
//   - engine exits 0  -> clean quit (UI closed / uninstaller) -> the
//     watchdog exits too, it does NOT restart the engine.
//   - engine exits non-zero or stops answering -> crash/hang ->
//     restart with backoff.
//
// Usage: vpn5g-watchdog.exe          (run the supervisor)
//
//	vpn5g-watchdog.exe stop     (ask the engine to quit cleanly,
//	                             then stop the running watchdog)
package main

import (
	"encoding/json"
	"fmt"
	"log"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"time"

	"golang.org/x/sys/windows"
)

const (
	watchdogMutexName = "TAHA VPN 5G Watchdog"
	engineName        = "vpn5g.exe"
	configURL         = "http://127.0.0.1:17890/api/config"
	quitURL           = "http://127.0.0.1:17890/api/quit"
	healthInterval    = 5 * time.Second
	healthTimeout     = 2 * time.Second
	maxFailures       = 2 // consecutive unanswered health checks before restart
)

// engineVersion is the version the supervised engine must report in
// /api/config. Baked in at build time:
//
//	-ldflags "-X main.engineVersion=v1.1.53"
var engineVersion = "v1.1.53"

var httpClient = &http.Client{Timeout: healthTimeout}

var logFile *os.File

func logf(format string, args ...any) {
	log.Printf(format, args...)
}

func appDataDir() string {
	dir, err := os.UserConfigDir()
	if err != nil || dir == "" {
		// Fall back to %LOCALAPPDATA% via env; UserConfigDir on Windows
		// already resolves to %LOCALAPPDATA%.
		if d := os.Getenv("LOCALAPPDATA"); d != "" {
			return filepath.Join(d, "TAHA VPN 5G")
		}
		return ""
	}
	return filepath.Join(dir, "TAHA VPN 5G")
}

func exeDir() string {
	exe, err := os.Executable()
	if err != nil {
		return ""
	}
	return filepath.Dir(exe)
}

func enginePath() string {
	return filepath.Join(exeDir(), engineName)
}

// configVersion asks the engine for /api/config and returns its version
// string ("v1.1.53") or "" when nothing answers.
func configVersion() string {
	resp, err := httpClient.Get(configURL)
	if err != nil {
		return ""
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return ""
	}
	var cfg struct {
		Version string `json:"version"`
	}
	if err := json.NewDecoder(resp.Body).Decode(&cfg); err != nil {
		return ""
	}
	return cfg.Version
}

func engineAnswers() bool { return configVersion() != "" }

func versionMatches() bool {
	v := configVersion()
	return v != "" && strings.EqualFold(strings.TrimPrefix(strings.TrimSpace(v), "v"),
		strings.TrimPrefix(strings.TrimSpace(engineVersion), "v"))
}

// quitEngine asks the engine to exit cleanly (exit code 0).
func quitEngine() {
	req, err := http.NewRequest(http.MethodPost, quitURL, nil)
	if err != nil {
		return
	}
	c := &http.Client{Timeout: 2 * time.Second}
	resp, err := c.Do(req)
	if err == nil {
		resp.Body.Close()
	}
}

// killEngineByName force-kills every vpn5g.exe. Used only when the
// engine does not answer (a hung process) or when a stale version is
// being replaced after a clean quit failed.
func killEngineByName() {
	cmd := exec.Command("taskkill", "/F", "/IM", engineName)
	_ = cmd.Run()
}

// waitForEngineQuiet polls /api/config until nothing answers or the
// deadline passes. True when the port went quiet.
func waitForEngineQuiet(timeout time.Duration) bool {
	deadline := time.Now().Add(timeout)
	for time.Now().Before(deadline) {
		if !engineAnswers() {
			return true
		}
		time.Sleep(500 * time.Millisecond)
	}
	return !engineAnswers()
}

// waitForEngineReady polls /api/config until it answers with our
// version, the engine process exits, or the deadline passes. It watches
// the handle's done channel — never a second cmd.Wait() (the start
// goroutine already owns Wait; a second Wait would return at once).
func waitForEngineReady(h *engineHandle, timeout time.Duration) bool {
	deadline := time.Now().Add(timeout)
	for time.Now().Before(deadline) {
		select {
		case <-h.done:
			return false
		default:
		}
		if versionMatches() {
			return true
		}
		time.Sleep(500 * time.Millisecond)
	}
	return versionMatches()
}

// engineProcessExists reports whether any vpn5g.exe process is alive,
// via tasklist. Used to tell a clean engine exit (process gone) from a
// hung engine (process alive, API dead).
func engineProcessExists() bool {
	out, err := exec.Command("tasklist", "/FI", "IMAGENAME eq vpn5g.exe", "/FO", "CSV", "/NH").Output()
	if err != nil {
		return false
	}
	return strings.Contains(strings.ToLower(string(out)), "vpn5g.exe")
}

type engineHandle struct {
	cmd *exec.Cmd
	// done closes when the engine process exits; exitCode holds the code.
	done     chan struct{}
	exitCode int
}

func startEngine(logWriter *os.File) *engineHandle {
	exe := enginePath()
	if _, err := os.Stat(exe); err != nil {
		logf("engine binary missing: %s (%v)", exe, err)
		return nil
	}
	cmd := exec.Command(exe)
	cmd.Dir = exeDir()
	cmd.Env = append(os.Environ(),
		"VPN5G_NO_BROWSER=1",
		"VPN5G_NO_TRAY=1",
	)
	// The engine's stdout/stderr go to engine.log (moved out of the UI
	// in 1.1.53: the UI no longer starts the engine, so it no longer
	// owns this stream).
	if logWriter != nil {
		cmd.Stdout = logWriter
		cmd.Stderr = logWriter
	}
	if err := cmd.Start(); err != nil {
		logf("engine start failed: %v", err)
		return nil
	}
	logf("engine started (pid %d)", cmd.Process.Pid)
	h := &engineHandle{cmd: cmd, done: make(chan struct{})}
	go func() {
		err := cmd.Wait()
		if cmd.ProcessState != nil {
			h.exitCode = cmd.ProcessState.ExitCode()
		} else if err != nil {
			h.exitCode = 1
		}
		logf("engine exited (code %d)", h.exitCode)
		close(h.done)
	}()
	return h
}

// ensureEngineRunning makes sure exactly one healthy engine of our
// version is answering. It kills a non-answering or stale holder first
// (the 1.1.52 KillNonAnsweringEngineAsync logic, moved here so it can
// never block the UI thread), then starts the bundled engine and waits
// for it to answer.
func ensureEngineRunning(logWriter *os.File) *engineHandle {
	if versionMatches() {
		return nil // an engine of our version already answers; adopt it
	}
	if engineAnswers() {
		// A stale engine answers: ask it to quit cleanly first.
		logf("stale engine answering (version %q) — expected %s, replacing it", configVersion(), engineVersion)
		quitEngine()
		if !waitForEngineQuiet(10 * time.Second) {
			logf("stale engine did not quit — killing by name")
			killEngineByName()
			waitForEngineQuiet(5 * time.Second)
		}
	} else {
		// Nothing answers, but a dead process may still hold the
		// single-instance mutex and the port — kill it before starting.
		killEngineByName()
		waitForEngineQuiet(5 * time.Second)
	}
	h := startEngine(logWriter)
	if h == nil {
		return nil
	}
	if waitForEngineReady(h, 30*time.Second) {
		return h
	}
	// Started but never answered: kill it; the supervisor loop retries
	// with backoff instead of blocking here.
	logf("engine started but never answered within 30 s — killing it")
	killEngineByName()
	select {
	case <-h.done:
	case <-time.After(5 * time.Second):
	}
	return nil
}

func singleInstance() bool {
	name, err := windows.UTF16PtrFromString(watchdogMutexName)
	if err != nil {
		return true
	}
	h, err := windows.CreateMutex(nil, false, name)
	if err == windows.ERROR_ALREADY_EXISTS {
		windows.CloseHandle(h)
		return false
	}
	if err != nil {
		log.Printf("watchdog mutex: %v (continuing)", err)
		return true
	}
	// Held for the life of the process; released by Windows on exit.
	_ = h
	return true
}

func run() int {
	dir := appDataDir()
	if dir != "" {
		_ = os.MkdirAll(dir, 0o755)
		logPath := filepath.Join(dir, "watchdog.log")
		if f, err := os.OpenFile(logPath, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o644); err == nil {
			log.SetOutput(f)
			logFile = f
			defer f.Close()
		}
	}
	log.SetFlags(log.LstdFlags)
	logf("vpn5g-watchdog starting (expecting engine %s)", engineVersion)

	if !singleInstance() {
		logf("another watchdog is already running — exiting")
		return 0
	}

	// Engine log: the watchdog owns the engine's stdout/stderr now.
	var engineLog *os.File
	if dir != "" {
		if f, err := os.OpenFile(filepath.Join(dir, "engine.log"), os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o644); err == nil {
			engineLog = f
			defer f.Close()
		}
	}

	backoff := time.Second
	for {
		h := ensureEngineRunning(engineLog)
		if h == nil {
			// Either an engine of our version already answers (adopted
			// — no child to wait on), or the start failed. Poll the
			// API: an adopted engine may die later, a failed start
			// must be retried.
			if versionMatches() {
				// Adopted a healthy engine: watch it via health checks.
				failures := 0
				adoptedCleanExit := false
				for {
					time.Sleep(healthInterval)
					if versionMatches() {
						failures = 0
						continue
					}
					if engineAnswers() {
						// Wrong version appeared: replace it.
						logf("engine version changed under us — replacing")
						break
					}
					if !engineProcessExists() {
						// The engine process is gone and the port is
						// quiet: somebody quit it cleanly (UI closed /
						// uninstaller). The watchdog exits too — it must
						// NOT restart an engine the user just quit.
						logf("adopted engine quit cleanly — watchdog exiting")
						adoptedCleanExit = true
						break
					}
					failures++
					logf("health check failed (%d/%d)", failures, maxFailures)
					if failures >= maxFailures {
						logf("engine not answering — killing and restarting")
						killEngineByName()
						waitForEngineQuiet(5 * time.Second)
						break
					}
				}
				if adoptedCleanExit {
					return 0
				}
				backoff = time.Second
				continue
			}
			logf("engine start failed — retry in %v", backoff)
			time.Sleep(backoff)
			if backoff < 30*time.Second {
				backoff *= 2
				if backoff > 30*time.Second {
					backoff = 30 * time.Second
				}
			}
			continue
		}

		// We own this engine child: wait for it to exit or fail health.
		backoff = time.Second
		failures := 0
		ticker := time.NewTicker(healthInterval)
		restart := false
		for !restart {
			select {
			case <-h.done:
				// Clean exit (code 0) means the UI/uninstaller asked
				// the engine to quit — the watchdog exits too.
				if h.exitCode == 0 {
					logf("engine quit cleanly — watchdog exiting")
					ticker.Stop()
					return 0
				}
				logf("engine crashed (code %d) — restarting", h.exitCode)
				restart = true
			case <-ticker.C:
				if versionMatches() {
					failures = 0
					continue
				}
				if engineAnswers() {
					// Something else answers with a wrong version.
					logf("engine replaced by a stale version — restarting ours")
					quitEngine()
					killEngineByName()
					restart = true
					continue
				}
				failures++
				logf("health check failed (%d/%d)", failures, maxFailures)
				if failures >= maxFailures {
					logf("engine not answering — killing and restarting")
					killEngineByName()
					select {
					case <-h.done:
					case <-time.After(5 * time.Second):
					}
					restart = true
				}
			}
		}
		ticker.Stop()
		// Small pause before the next start so a crash loop cannot spin.
		time.Sleep(backoff)
		if backoff < 30*time.Second {
			backoff *= 2
			if backoff > 30*time.Second {
				backoff = 30 * time.Second
			}
		}
	}
}

// stop asks the engine to quit cleanly, then stops the running
// watchdog. The engine's clean exit (code 0) makes the watchdog exit
// by itself; if the engine is hung, kill both by name (excluding this
// process itself from the watchdog kill).
func stop() int {
	quitEngine()
	// Give the clean path a few seconds: engine exits 0 -> watchdog exits.
	deadline := time.Now().Add(8 * time.Second)
	for time.Now().Before(deadline) {
		if !engineAnswers() {
			time.Sleep(500 * time.Millisecond)
			return 0
		}
		time.Sleep(500 * time.Millisecond)
	}
	// Hung engine: kill the watchdog FIRST (otherwise it restarts the
	// engine we are about to kill), then the engine.
	self := os.Getpid()
	_ = exec.Command("taskkill", "/F", "/IM", "vpn5g-watchdog.exe",
		"/FI", fmt.Sprintf("PID ne %d", self)).Run()
	time.Sleep(500 * time.Millisecond)
	killEngineByName()
	return 0
}

func main() {
	log.SetFlags(log.LstdFlags)
	if len(os.Args) > 1 && os.Args[1] == "stop" {
		os.Exit(stop())
	}
	os.Exit(run())
}
