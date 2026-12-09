// safemode.go — Instagram Safe Mode, ported from Android
// Vpn5gInstagramSafeMode.kt (1.1.43 item 7).
//
// When ON, the tunnel country is PINNED to one country chosen by the
// user: automatic picks, failover and standby only consider servers of
// that country. If every server of the pinned country is down, the
// never-give-up chains keep retrying INSIDE the country — never a
// silent jump to another country. An explicit manual server pick is
// never overridden by the pin.
//
// Subscriber-only (Android 1.1.43): a free or gift-only user never gets
// a pin, even if the mode was left ON in storage. The daemon reads the
// cached subscription; the UI gates on live subscriber state.

package main

import (
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"sync"
)

type safeModeSettings struct {
	Enabled bool   `json:"ig_safe_enabled"`
	Country string `json:"ig_safe_country"`
}

type safeModeStoreT struct {
	mu sync.Mutex
	s  safeModeSettings
}

var safeMode = &safeModeStoreT{}

func safeModeFilePath() (string, error) {
	dir, err := appDataDir()
	if err != nil {
		return "", err
	}
	return filepath.Join(dir, "settings.json"), nil
}

func (m *safeModeStoreT) load() {
	p, err := safeModeFilePath()
	if err != nil {
		return
	}
	data, err := os.ReadFile(p)
	if err != nil {
		return
	}
	var s safeModeSettings
	if err := json.Unmarshal(data, &s); err == nil {
		s.Country = normalizeCountryCode(s.Country)
		m.mu.Lock()
		m.s = s
		m.mu.Unlock()
	}
}

func (m *safeModeStoreT) save() {
	m.mu.Lock()
	s := m.s
	m.mu.Unlock()
	p, err := safeModeFilePath()
	if err != nil {
		return
	}
	_ = os.MkdirAll(filepath.Dir(p), 0o700)
	data, _ := json.Marshal(s)
	_ = os.WriteFile(p, data, 0o600)
}

func (m *safeModeStoreT) get() safeModeSettings {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.s
}

func (m *safeModeStoreT) set(enabled bool, country string) {
	m.mu.Lock()
	m.s = safeModeSettings{Enabled: enabled, Country: normalizeCountryCode(country)}
	m.mu.Unlock()
	m.save()
}

func normalizeCountryCode(code string) string {
	return strings.ToUpper(strings.TrimSpace(code))
}

// pinnedCountry returns the pinned country code, or "" when the mode is
// off, no country is stored, or the user is not a subscriber.
func pinnedCountry() string {
	s := safeMode.get()
	if !s.Enabled || s.Country == "" {
		return ""
	}
	sub := subCache.get()
	if !sub.active() || sub.isGift() {
		return ""
	}
	return s.Country
}

func matchesPinned(countryCode, pinned string) bool {
	if pinned == "" {
		return true
	}
	return normalizeCountryCode(countryCode) == pinned
}

// filterByPin keeps only servers of the pinned country (all when no pin).
func filterByPin(servers []*ServerEntry, pinned string) []*ServerEntry {
	if pinned == "" {
		return servers
	}
	var out []*ServerEntry
	for _, e := range servers {
		if matchesPinned(e.CountryCode, pinned) {
			out = append(out, e)
		}
	}
	return out
}

// defaultCountryCode picks the pin when the user turns the mode on
// without choosing: (1) the current server's country if connected,
// (2) fastest real-probed server, (3) fastest pinged server,
// (4) first server carrying a code. Nil-safe: returns "" when none.
func defaultCountryCode(servers []*ServerEntry, current *ServerEntry) string {
	if current != nil && current.CountryCode != "" {
		return current.CountryCode
	}
	// Fastest TLS-proven, then fastest pinged (lowest PingMs wins).
	best := ""
	bestPing := int64(0)
	for _, e := range servers {
		if e.TLSProven && e.PingMs > 0 && e.CountryCode != "" &&
			(best == "" || e.PingMs < bestPing) {
			best, bestPing = e.CountryCode, e.PingMs
		}
	}
	if best != "" {
		return best
	}
	for _, e := range servers {
		if e.PingMs > 0 && e.CountryCode != "" &&
			(best == "" || e.PingMs < bestPing) {
			best, bestPing = e.CountryCode, e.PingMs
		}
	}
	if best != "" {
		return best
	}
	for _, e := range servers {
		if e.CountryCode != "" {
			return e.CountryCode
		}
	}
	return ""
}
