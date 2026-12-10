package main

// diagnostics.go — automatic diagnostics upload (1.1.50).
//
// Aref's order: "check the log without me sending it". When the server
// list is still empty 30 s after the engine is ready, the engine uploads
// a small diagnostics row to Supabase itself — the maintainer reads it
// from the `diagnostics` table, the user never sends a file.
//
// The upload reuses the existing Supabase anon key + supabasePost helper
// (auth.go); the key is a PUBLIC client key by design, safe to ship.
// Best-effort only: a missing table, a blocked network, or any error is
// logged and ignored — diagnostics never blocks a refresh, a connect,
// or startup. Uploads are throttled to at most one per hour.
//
// NEVER any secrets: the payload carries counts and the refresh error
// only — no server URIs (they contain passwords), no tokens, no emails.
// Log lines are filtered before sending: any line containing "://" (a
// config URI) or a secret word is dropped.

import (
	"io"
	"log"
	"os"
	"runtime"
	"strings"
	"sync"
	"time"
)

var engineStartTime = time.Now()

// --- in-memory tail of the engine's own log -------------------------------

const (
	diagLogLines   = 120 // lines kept
	diagLogLineMax = 300 // chars per line
)

type diagLogRing struct {
	mu    sync.Mutex
	lines []string
	buf   []byte
}

func (r *diagLogRing) Write(p []byte) (int, error) {
	r.mu.Lock()
	defer r.mu.Unlock()
	r.buf = append(r.buf, p...)
	for {
		i := -1
		for j, b := range r.buf {
			if b == '\n' {
				i = j
				break
			}
		}
		if i < 0 {
			break
		}
		line := strings.TrimRight(string(r.buf[:i]), "\r")
		r.buf = r.buf[i+1:]
		if len(line) > diagLogLineMax {
			line = line[:diagLogLineMax]
		}
		r.lines = append(r.lines, line)
		if len(r.lines) > diagLogLines {
			r.lines = r.lines[len(r.lines)-diagLogLines:]
		}
	}
	return len(p), nil
}

func (r *diagLogRing) tail() []string {
	r.mu.Lock()
	defer r.mu.Unlock()
	out := make([]string, len(r.lines))
	copy(out, r.lines)
	return out
}

var diagLog = &diagLogRing{}

func init() {
	// Keep stderr as the log destination (the WPF UI captures it into
	// engine.log) and mirror every line into the in-memory tail.
	log.SetOutput(io.MultiWriter(os.Stderr, diagLog))
}

var diagSecretWords = []string{
	"://", // config URIs carry passwords
	"password", "passwd", "token", "secret", "apikey", "api_key",
	"authorization", "bearer", "private_key", "client_secret",
}

func diagSanitizedLogTail() []string {
	var out []string
	for _, line := range diagLog.tail() {
		lower := strings.ToLower(line)
		secret := false
		for _, w := range diagSecretWords {
			if strings.Contains(lower, w) {
				secret = true
				break
			}
		}
		if !secret {
			out = append(out, line)
		}
	}
	return out
}

// --- upload ---------------------------------------------------------------

type diagnosticsPayload struct {
	App           string   `json:"app"`
	EngineVersion string   `json:"engine_version"`
	DeviceID      string   `json:"device_id"`
	Reason        string   `json:"reason"`
	ServersCount  int      `json:"servers_count"`
	Fetched       int      `json:"fetched"`
	Published     int      `json:"published"`
	RefreshError  string   `json:"refresh_error"`
	UptimeSeconds int64    `json:"uptime_seconds"`
	Platform      string   `json:"platform"`
	LogTail       []string `json:"log_tail"`
}

var (
	diagUploadMu   sync.Mutex
	diagLastUpload time.Time
)

// maybeUploadEmptyListDiagnostics uploads once (at most one per hour)
// when the list is still empty 30 s after the engine started. Called
// from refreshFast after a publish and from main 30 s after startup.
func (s *serverStore) maybeUploadEmptyListDiagnostics() {
	if len(s.getServers()) != 0 {
		return
	}
	if time.Since(engineStartTime) < 30*time.Second {
		return
	}
	diagUploadMu.Lock()
	if !diagLastUpload.IsZero() && time.Since(diagLastUpload) < time.Hour {
		diagUploadMu.Unlock()
		return
	}
	diagLastUpload = time.Now()
	diagUploadMu.Unlock()
	go uploadDiagnostics(s, "empty_server_list")
}

func uploadDiagnostics(s *serverStore, reason string) {
	defer func() {
		// Diagnostics must never crash the engine.
		_ = recover()
	}()
	fetched, published, refreshErr, _ := s.refreshStatus()
	payload := diagnosticsPayload{
		App:           "vpn5g-windows",
		EngineVersion: appVersion,
		DeviceID:      deviceStore.deviceID(),
		Reason:        reason,
		ServersCount:  len(s.getServers()),
		Fetched:       fetched,
		Published:     published,
		RefreshError:  refreshErr,
		UptimeSeconds: int64(time.Since(engineStartTime) / time.Second),
		Platform:      runtime.GOOS,
		LogTail:       diagSanitizedLogTail(),
	}
	// The `diagnostics` table does not exist until
	// supabase-diagnostics.sql has been run in the Supabase SQL editor
	// (anon INSERT policy). Until then this fails with 404/403 and is
	// only logged — the app works exactly the same.
	code, _, err := supabasePost("/rest/v1/diagnostics", payload, "")
	if err != nil {
		log.Printf("diagnostics: upload failed: %v (table may not exist yet — see supabase-diagnostics.sql)", err)
		return
	}
	if code >= 300 {
		log.Printf("diagnostics: upload rejected with HTTP %d (table/policy may not exist yet — see supabase-diagnostics.sql)", code)
		return
	}
	log.Printf("diagnostics: uploaded (%s, %d servers)", reason, payload.ServersCount)
}
