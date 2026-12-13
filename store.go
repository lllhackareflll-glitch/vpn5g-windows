// store.go — the server pool: fetch, validate, ping, cache, publish.
//
// Android parity (Vpn5gSync.kt 1.1.43):
//   - Entry is instant: the engine loads the disk cache at startup and
//     shows >=20 active servers in under a second; refresh runs in the
//     background. A bundled snapshot covers first run with no cache.
//   - Fast refresh (manual, <=5 s): all sources fetched IN PARALLEL
//     (4 s timeout each), 150-candidate evenly-spread sample, TCP ping
//     with a 2.5 s start deadline, carry-over of stored servers the
//     deadline did not reach, publish-first (the list appears in
//     seconds), full sweep afterwards in the background.
//   - No-shrink merge: a refresh never shrinks the list — only servers
//     PROVEN dead this round are dropped.
//   - Ping contract: >0 measured alive, 0 never probed, -1 proven dead.
//     Dead (-1) and unmeasured (0) are never shown and never free.
//   - Free-20 (selectFreeGuids / freeFillSorted): real-probed servers
//     first by delay, then TCP-live fill (ping > 0 only). Here the
//     real-probe equivalent is a direct TCP (+TLS when applicable)
//     handshake probe of the fastest 24 (Android standby liveness).
//   - Invalid configs (validator.go) are dropped at sync; only the
//     count is logged, never the URI.

package main

import (
	"crypto/sha1"
	"crypto/tls"
	_ "embed"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"io"
	"log"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"sync"
	"time"
)

const (
	// The app's own curated lists live on Supabase (the Hugging Face
	// Space that used to host them was disabled 2026-12-03).
	liveConfigsURL = "https://atvcpfnnmwguhjvhbbfj.supabase.co/storage/v1/object/public/vpn5g-config/live_configs.json"
	subTxtURL      = "https://atvcpfnnmwguhjvhbbfj.supabase.co/storage/v1/object/public/vpn5g-config/sub.txt"
	freeV2rayURL   = "https://raw.githubusercontent.com/0xRadikal/Free-v2ray-Configs/main/verified/configs.txt"
	barryFarURL    = "https://raw.githubusercontent.com/barry-far/V2ray-Config/main/All_Configs_Sub.txt"
	appConfigURL   = "https://atvcpfnnmwguhjvhbbfj.supabase.co/storage/v1/object/public/vpn5g-config/app_config.json"

	// Per GitHub source, ping-test at most this many sampled lines per refresh.
	maxSamplePerGitHub = 300
	// Quick-refresh candidate cap (Android QUICK_CANDIDATE_CAP).
	quickCandidateCap = 150
	pingTimeout       = 3 * time.Second
	fastPingTimeout   = 1500 * time.Millisecond
	pingWorkers       = 32
	refreshInterval   = 5 * time.Minute
	// fastFetchTimeout is the per-source fetch timeout on the fast path
	// (Android FAST_FETCH_TIMEOUT_MS = 4000).
	fastFetchTimeout = 4 * time.Second
	// fastPingStartDeadline: no new ping starts after this (Android
	// FAST_PING_START_DEADLINE_MS = 2500).
	fastPingStartDeadline = 2500 * time.Millisecond
	// First launch (empty store): the ping pass gets a longer budget —
	// the list must actually appear, so more candidates get attempted
	// before the deadline cuts the round short.
	firstLaunchPingTimeout       = 3 * time.Second
	firstLaunchPingStartDeadline = 10 * time.Second
	// tlsProbeCandidates: fastest N get the TCP+TLS handshake probe.
	tlsProbeCandidates = 24
)

// fastHTTPClient is the shared client for the fast-path fetches
// (fetchSubscription / fetchExtraSources), 4 s per source. A package
// var so tests can swap its Transport and simulate a dead network.
var fastHTTPClient = &http.Client{Timeout: fastFetchTimeout}

//go:embed bundled-servers.json
var bundledServersJSON []byte

// builtInExtraSources: worldwide public subscription sources, verified
// live 2026-12-07. Built in so the app has them even before its first
// remote-config fetch (they are also in app_config.json config_sources).
// Every entry is fetched with the same 300-line sample cap as the other
// GitHub sources; parseLink neutralises every config name.
var builtInExtraSources = []string{
	"https://raw.githubusercontent.com/Au1rxx/free-vpn-subscriptions/main/output/v2ray-base64.txt",
	"https://raw.githubusercontent.com/miladtahanian/V2RayScrapeByCountry/main/output_configs/Vless.txt",
	"https://raw.githubusercontent.com/miladtahanian/V2RayScrapeByCountry/main/output_configs/Trojan.txt",
	"https://raw.githubusercontent.com/miladtahanian/V2RayScrapeByCountry/main/output_configs/Vmess.txt",
	"https://raw.githubusercontent.com/miladtahanian/V2RayScrapeByCountry/main/output_configs/ShadowSocks.txt",
	"https://raw.githubusercontent.com/MohammadBahemmat/V2ray-Collector/main/all_servers.txt",
	"https://raw.githubusercontent.com/MohammadBahemmat/V2ray-Collector/main/servers/vless_servers.txt",
	"https://raw.githubusercontent.com/MohammadBahemmat/V2ray-Collector/main/servers/vmess_servers.txt",
	"https://raw.githubusercontent.com/MohammadBahemmat/V2ray-Collector/main/servers/trojan_servers.txt",
	"https://raw.githubusercontent.com/MohammadBahemmat/V2ray-Collector/main/servers/ss_servers.txt",
	"https://raw.githubusercontent.com/morpheusadam/v2ray-config/main/subs/bundles/reality.txt",
	"https://raw.githubusercontent.com/mahdibland/ShadowsocksAggregator/master/Eternity.txt",
	"https://raw.githubusercontent.com/free18/v2ray/main/v.txt",
}

var httpClient = &http.Client{Timeout: 20 * time.Second}

// ServerEntry is one ping-tested, showable server.
type ServerEntry struct {
	ID          string `json:"id"`
	Protocol    string `json:"protocol"`
	Country     string `json:"country"`
	CountryCode string `json:"country_code"`
	CountryFa   string `json:"country_fa"`
	Flag        string `json:"flag"`
	Name        string `json:"name"`
	URI         string `json:"uri"`
	Host        string `json:"host"`
	Port        int    `json:"port"`
	PingMs      int64  `json:"ping_ms"`
	Free        bool   `json:"free"`
	// TLSProven: the server answered a direct TCP (+TLS when applicable)
	// handshake probe — Android's real-ping equivalent. Only servers
	// with PingMs > 0 are ever shown; TLSProven ranks auto-pick first.
	TLSProven bool `json:"tls_proven"`
	// Validation fields (never serialised): filled by parseLink from the
	// share link, used by validator.go. See Vpn5gServerValidator.kt.
	UUID        string `json:"-"`
	Password    string `json:"-"`
	Method      string `json:"-"` // SS cipher / VMess scy
	Security    string `json:"-"` // "tls" | "reality" | "none"
	SNI         string `json:"-"`
	PBK         string `json:"-"` // Reality public key
	SID         string `json:"-"` // Reality short id
	Network     string `json:"-"` // ws | grpc | tcp | http | xhttp
	ServiceName string `json:"-"` // gRPC service name
	Path        string `json:"-"`
	HostHeader  string `json:"-"`
	Fingerprint string `json:"-"`
	ALPN        string `json:"-"`
	HeaderType  string `json:"-"`
	Insecure    bool   `json:"-"`
	Encryption  string `json:"-"` // VLESS encryption param
	Flow        string `json:"-"` // VLESS/Trojan flow
	AlterID     int    `json:"-"`
}

// CountryGroup is one country section for the servers UI (Android
// Vpn5gCountryGroups): flag + Persian name + server count + one-tap
// connect to the fastest server.
type CountryGroup struct {
	Code      string `json:"code"`
	Flag      string `json:"flag"`
	NameFa    string `json:"name_fa"`
	Name      string `json:"name"`
	Count     int    `json:"count"`
	FreeCount int    `json:"free_count"`
	FastestID string `json:"fastest_id"`
	HasFree   bool   `json:"has_free"`
}

type serverStore struct {
	mu         sync.RWMutex
	servers    []*ServerEntry
	updatedAt  time.Time
	refreshing bool
	// Last refresh outcome, for the UI's empty state: what the last
	// refresh fetched/published and why it may have come up empty.
	lastRefreshAt        time.Time
	lastRefreshFetched   int
	lastRefreshPublished int
	lastRefreshErr       string // "" | "fetch_failed"
}

func (s *serverStore) refreshStatus() (fetched, published int, err string, at time.Time) {
	s.mu.RLock()
	defer s.mu.RUnlock()
	return s.lastRefreshFetched, s.lastRefreshPublished, s.lastRefreshErr, s.lastRefreshAt
}

func newServerStore() *serverStore {
	s := &serverStore{}
	s.loadDiskCache()
	return s
}

func (s *serverStore) getServers() []*ServerEntry {
	s.mu.RLock()
	defer s.mu.RUnlock()
	out := make([]*ServerEntry, len(s.servers))
	copy(out, s.servers)
	return out
}

func (s *serverStore) getByID(id string) *ServerEntry {
	s.mu.RLock()
	defer s.mu.RUnlock()
	for _, e := range s.servers {
		if e.ID == id {
			return e
		}
	}
	return nil
}

func (s *serverStore) status() (count int, updatedAt time.Time, refreshing bool) {
	s.mu.RLock()
	defer s.mu.RUnlock()
	return len(s.servers), s.updatedAt, s.refreshing
}

// --- disk cache: entry is instant, refresh happens behind it ---

func serverCachePath() (string, error) {
	dir, err := appDataDir()
	if err != nil {
		return "", err
	}
	return filepath.Join(dir, "servers-cache.json"), nil
}

func (s *serverStore) loadDiskCache() {
	p, err := serverCachePath()
	if err != nil {
		return
	}
	data, err := os.ReadFile(p)
	if err != nil {
		return
	}
	var cached []*ServerEntry
	if err := json.Unmarshal(data, &cached); err != nil || len(cached) == 0 {
		return
	}
	var out []*ServerEntry
	for _, c := range cached {
		// Re-parse the URI: validation fields and country codes are not
		// serialised, and a stale cache must never resurrect an invalid
		// config.
		e, err := parseLink(c.URI)
		if err != nil || validateEntry(e) != ValidationOK {
			continue
		}
		if c.PingMs < 0 {
			continue
		}
		// PingMs == 0 (unmeasured) loads too: an unmeasured server is
		// shown as "—" and re-measured by the sweep, never dropped
		// just because its last ping never happened.
		e.PingMs = c.PingMs
		e.Free = c.Free
		e.TLSProven = c.TLSProven
		out = append(out, e)
	}
	if len(out) == 0 {
		return
	}
	sort.Slice(out, func(i, j int) bool { return out[i].PingMs < out[j].PingMs })
	s.mu.Lock()
	s.servers = out
	s.updatedAt = time.Now()
	s.mu.Unlock()
	log.Printf("server cache loaded: %d servers", len(out))
}

func (s *serverStore) saveDiskCache() {
	s.mu.RLock()
	list := make([]*ServerEntry, len(s.servers))
	copy(list, s.servers)
	s.mu.RUnlock()
	// Never persist an empty publish: a crash or a failed refresh must
	// not wipe the last good cache with an empty file.
	if len(list) == 0 {
		return
	}
	p, err := serverCachePath()
	if err != nil {
		return
	}
	_ = os.MkdirAll(filepath.Dir(p), 0o700)
	data, err := json.Marshal(list)
	if err != nil {
		return
	}
	_ = os.WriteFile(p, data, 0o600)
}

// --- refresh ---

func (s *serverStore) refreshLoop() {
	s.refresh()
	for range time.Tick(refreshInterval) {
		s.refresh()
	}
}

// refresh is the background full refresh (5 min tick): same fast path
// as a manual refresh, then a background sweep.
func (s *serverStore) refresh() {
	s.refreshFast()
	go s.sweepStoredServers()
}

// refreshFast fetches all sources in parallel, pings with a start
// deadline, carries over stored servers the deadline did not reach,
// and publishes within seconds. It never shrinks the list: only
// servers proven dead this round are dropped.
func (s *serverStore) refreshFast() {
	s.mu.Lock()
	if s.refreshing {
		s.mu.Unlock()
		return
	}
	s.refreshing = true
	s.mu.Unlock()
	defer func() {
		s.mu.Lock()
		s.refreshing = false
		s.mu.Unlock()
	}()

	stored := s.getServers()
	firstLaunch := len(stored) == 0
	storedByURI := map[string]*ServerEntry{}
	for _, e := range stored {
		storedByURI[e.URI] = e
	}

	// Fetch every source in parallel (4 s each). app_config's extra
	// sources are read first (one quick call) so they join the same
	// parallel round instead of stalling the publish afterwards.
	urls := []string{liveConfigsURL, subTxtURL, freeV2rayURL, barryFarURL}
	urls = append(urls, builtInExtraSources...)
	urls = append(urls, fetchExtraSources()...)

	type fetchRes struct {
		entries []*ServerEntry
	}
	resCh := make(chan fetchRes, len(urls))
	for _, u := range urls {
		go func(u string) {
			maxSample := maxSamplePerGitHub
			if u == liveConfigsURL {
				resCh <- fetchRes{fetchLiveConfigs()}
				return
			}
			if u == subTxtURL {
				maxSample = 0 // our own subscription: no cap
			}
			resCh <- fetchRes{fetchSubscription(u, maxSample)}
		}(u)
	}
	seen := map[string]bool{}
	var all []*ServerEntry
	invalid := 0
	add := func(e *ServerEntry) {
		if e == nil || e.URI == "" || seen[e.URI] {
			return
		}
		seen[e.URI] = true
		if validateEntry(e) != ValidationOK {
			invalid++
			return
		}
		all = append(all, e)
	}
	for range urls {
		res := <-resCh
		for _, e := range res.entries {
			add(e)
		}
	}
	if invalid > 0 {
		log.Printf("refresh: dropped %d invalid configs", invalid)
	}

	refreshErr := ""
	if len(all) == 0 {
		// Nothing fetched: fall back to the embedded snapshot, ALWAYS —
		// not only on first launch (1.1.50). A stored list can be
		// non-empty yet stale/empty after a sweep, and a refresh that
		// fetches nothing must still show the bundled servers instead
		// of leaving the user with an empty list. The merge below keeps
		// every stored server too, so this never shrinks the list.
		for _, e := range bundledServers() {
			add(e)
		}
		if len(all) == 0 {
			refreshErr = "fetch_failed"
			log.Printf("refresh: all sources failed and no bundled snapshot, keeping %d stored servers", len(stored))
			s.setRefreshStatus(0, len(stored), refreshErr)
			s.maybeUploadEmptyListDiagnostics()
			return
		}
	}

	// Carry over stored pings so a server the deadline does not reach
	// keeps its last measured delay instead of showing as unmeasured.
	for _, e := range all {
		if old, ok := storedByURI[e.URI]; ok && old.PingMs > 0 {
			e.PingMs = old.PingMs
			e.TLSProven = old.TLSProven
		}
	}

	// No-shrink merge: keep every stored server — a refresh never
	// drops anything. The background sweep is the only thing that
	// removes a server, and only when it freshly proves it dead.
	published := all
	for _, e := range stored {
		if !seen[e.URI] {
			published = append(published, e)
			seen[e.URI] = true
		}
	}

	// Publish the fetched candidates IMMEDIATELY — the list must appear
	// on first launch even before any ping has run. Unmeasured servers
	// show ping "—" until the pass below measures them; the UI polls
	// /api/servers every second and fills the pings in as they land.
	sortServersForDisplay(published)
	applyFreeFlags(published)
	s.mu.Lock()
	s.servers = published
	s.updatedAt = time.Now()
	s.mu.Unlock()
	s.setRefreshStatus(len(all), len(published), refreshErr)
	log.Printf("refresh: %d servers published immediately (%d fetched)", len(published), len(all))

	// Fast ping: 32 workers; on first launch the budget is longer
	// (10 s start deadline, 3 s per host) so the round actually
	// reaches most candidates instead of dropping them as "unreached"
	// forever. Unreached candidates stay in the published list as
	// unmeasured — the sweep measures them.
	pingTimeout := fastPingTimeout
	pingDeadline := fastPingStartDeadline
	if firstLaunch {
		pingTimeout = firstLaunchPingTimeout
		pingDeadline = firstLaunchPingStartDeadline
	}
	live, _ := pingEntriesDeadline(published, pingTimeout, pingDeadline)
	// Ping results land in place (the same entry pointers the UI
	// already shows), so re-sort + re-flag and persist — never an
	// empty save.
	sortServersForDisplay(published)
	applyFreeFlags(published)
	s.mu.Lock()
	s.servers = published
	s.updatedAt = time.Now()
	s.mu.Unlock()
	s.saveDiskCache()
	s.setRefreshStatus(len(all), len(published), refreshErr)
	log.Printf("refresh: %d servers published (%d live this round)", len(published), len(live))
	// 1.1.50: if the list is still empty, send diagnostics automatically
	// (throttled, only after 30 s uptime) — see diagnostics.go.
	s.maybeUploadEmptyListDiagnostics()

	// Real-probe the fastest 24 in the background (Android standby
	// liveness): TCP + TLS handshake; TLS-proven servers rank first for
	// free-20 and auto-pick. The list is already published — this only
	// refines the ranking.
	go s.probeTLS(published)
}

// setRefreshStatus records the last refresh outcome for the UI.
func (s *serverStore) setRefreshStatus(fetched, published int, err string) {
	s.mu.Lock()
	s.lastRefreshFetched = fetched
	s.lastRefreshPublished = published
	s.lastRefreshErr = err
	s.lastRefreshAt = time.Now()
	s.mu.Unlock()
}

// sortServersForDisplay orders by (TLS-proven first, ping asc). Ping <= 0
// sorts last; such entries never reach the UI anyway.
func sortServersForDisplay(list []*ServerEntry) {
	sort.Slice(list, func(i, j int) bool {
		if list[i].TLSProven != list[j].TLSProven {
			return list[i].TLSProven
		}
		pi, pj := list[i].PingMs, list[j].PingMs
		if pi <= 0 {
			pi = 1 << 62
		}
		if pj <= 0 {
			pj = 1 << 62
		}
		return pi < pj
	})
}

// stickyFreeIDs remembers the previous free-20 so the set does not
// reshuffle under the user while probes complete: without this, a
// server shown as free could turn VIP (403) between the list paint
// and the tap (proven by the 1.1.56 real-use CI gate).
var stickyFreeMu sync.Mutex
var stickyFreeIDs = map[string]bool{}

// applyFreeFlags marks the free-20 (Android selectFreeGuids): real-probed
// first by delay, then TCP-live fill — ping > 0 only, never -1 or 0.
// Previously-free servers that are still alive keep their slot.
func applyFreeFlags(list []*ServerEntry) {
	ordered := make([]*ServerEntry, len(list))
	copy(ordered, list)
	sortServersForDisplay(ordered)
	stickyFreeMu.Lock()
	prev := stickyFreeIDs
	stickyFreeMu.Unlock()
	for _, e := range list {
		e.Free = false
	}
	n := 0
	for _, e := range ordered {
		if n >= freeLimit {
			break
		}
		if prev[e.ID] && e.PingMs > 0 {
			e.Free = true
			n++
		}
	}
	for _, e := range ordered {
		if e.Free {
			continue
		}
		if n >= freeLimit {
			break
		}
		if e.PingMs <= 0 {
			continue
		}
		e.Free = true
		n++
	}
	// Provisional fill (1.1.49): on first launch nothing is measured
	// yet — fill the remaining free slots with unmeasured servers
	// (ping == 0, shown as "—") so the free tab is never empty.
	// Proven-dead (ping < 0) is never free. A connect to an
	// unmeasured server is verified by the tunnel check and fails over
	// if the server is dead, so this cannot strand the user.
	for _, e := range ordered {
		if n >= freeLimit {
			break
		}
		if e.PingMs == 0 {
			e.Free = true
			n++
		}
	}
	next := map[string]bool{}
	for _, e := range list {
		if e.Free {
			next[e.ID] = true
		}
	}
	stickyFreeMu.Lock()
	stickyFreeIDs = next
	stickyFreeMu.Unlock()
}

// probeTLS runs the TCP (+TLS handshake when applicable) probe over the
// fastest candidates and refreshes TLSProven + free flags afterwards.
func (s *serverStore) probeTLS(list []*ServerEntry) {
	n := tlsProbeCandidates
	if len(list) < n {
		n = len(list)
	}
	cands := make([]*ServerEntry, n)
	copy(cands, list[:n])
	var wg sync.WaitGroup
	for _, e := range cands {
		wg.Add(1)
		go func(e *ServerEntry) {
			defer wg.Done()
			e.TLSProven = probeServerTLS(e)
		}(e)
	}
	wg.Wait()
	s.mu.Lock()
	sortServersForDisplay(s.servers)
	applyFreeFlags(s.servers)
	s.mu.Unlock()
	s.saveDiskCache()
}

// probeServerTLS dials host:port (2 s); when the entry uses TLS/REALITY
// it also attempts a TLS handshake with the entry's SNI. A failed
// handshake with a good TCP still counts reachable, ranked lower.
func probeServerTLS(e *ServerEntry) bool {
	addr := net.JoinHostPort(e.Host, itoa(e.Port))
	conn, err := net.DialTimeout("tcp", addr, 2*time.Second)
	if err != nil {
		return false
	}
	defer conn.Close()
	sec := strings.ToLower(strings.TrimSpace(e.Security))
	if sec != "tls" && sec != "reality" {
		return true
	}
	_ = conn.SetDeadline(time.Now().Add(2 * time.Second))
	tlsConn := tlsClient(conn, firstNonEmpty(e.SNI, e.Host))
	if tlsConn == nil {
		return false
	}
	defer tlsConn.Close()
	if err := tlsConn.Handshake(); err != nil {
		return false
	}
	return true
}

// tlsClient wraps a TCP conn for a TLS handshake attempt.
func tlsClient(conn net.Conn, serverName string) *tls.Conn {
	return tls.Client(conn, &tls.Config{ServerName: serverName, InsecureSkipVerify: true})
}

// sweepStoredServers re-pings the stored list in the background
// (Android sweepStoredServers): unmeasured first, bounded to 300 per
// round; a stored server is removed only when freshly proven dead.
func (s *serverStore) sweepStoredServers() {
	stored := s.getServers()
	if len(stored) == 0 {
		return
	}
	cands := make([]*ServerEntry, len(stored))
	copy(cands, stored)
	sort.Slice(cands, func(i, j int) bool { return cands[i].PingMs < cands[j].PingMs })
	if len(cands) > 300 {
		cands = cands[:300]
	}
	live, _ := pingEntriesDeadline(cands, pingTimeout, 0)
	liveByURI := map[string]int64{}
	for _, e := range live {
		liveByURI[e.URI] = e.PingMs
	}
	// 1.1.50: a sweep round that proves NOTHING live proves nothing
	// about the servers — it proves the measurement path is broken
	// (filtered network, no route to those hosts). Dropping the whole
	// list on that evidence empties the UI seconds after a refresh
	// published it. Keep everything and let the next refresh retry.
	if len(live) == 0 {
		log.Printf("sweep: 0 of %d servers answered — keeping the list, measurement path looks broken", len(cands))
		return
	}
	s.mu.Lock()
	var kept []*ServerEntry
	for _, e := range s.servers {
		if ms, ok := liveByURI[e.URI]; ok {
			e.PingMs = ms
			kept = append(kept, e)
		} else {
			// Not in this sweep round (over the 300 cap): keep as-is.
			wasCandidate := false
			for _, c := range cands {
				if c.URI == e.URI {
					wasCandidate = true
					break
				}
			}
			if !wasCandidate {
				kept = append(kept, e)
			}
			// Else: pinged-and-dead this round — dropped.
		}
	}
	sortServersForDisplay(kept)
	applyFreeFlags(kept)
	s.servers = kept
	s.updatedAt = time.Now()
	s.mu.Unlock()
	s.saveDiskCache()
}

// countryGroups builds Android-style country sections from the current
// list. sortMode "sections" = free-first -> size desc -> label asc
// (home screen); "premium" = size desc only; "sanctioned" = bypass
// countries sorted by priorityOf then size desc.
func (s *serverStore) countryGroups(sortMode string) []CountryGroup {
	servers := s.getServers()
	byCode := map[string][]*ServerEntry{}
	for _, e := range servers {
		code := e.CountryCode
		byCode[code] = append(byCode[code], e)
	}
	var groups []CountryGroup
	for code, list := range byCode {
		g := CountryGroup{Code: code, Flag: flagForCode(code)}
		if code == "" {
			g.NameFa = "بین‌الملل"
			g.Name = "Other"
		} else {
			g.NameFa = faNameForCode[code]
			if g.NameFa == "" {
				g.NameFa = code
			}
			g.Name = flagToCountry[code]
			if g.Name == "" {
				g.Name = code
			}
		}
		g.Count = len(list)
		fastest := list[0]
		for _, e := range list {
			if e.Free {
				g.FreeCount++
			}
			if e.PingMs > 0 && (fastest.PingMs <= 0 || e.PingMs < fastest.PingMs) {
				fastest = e
			}
		}
		g.FastestID = fastest.ID
		g.HasFree = g.FreeCount > 0
		groups = append(groups, g)
	}
	switch sortMode {
	case "premium":
		sort.Slice(groups, func(i, j int) bool { return groups[i].Count > groups[j].Count })
	case "sanctioned":
		groups = filterSanctionGroups(groups)
		sort.Slice(groups, func(i, j int) bool {
			pi, pj := sanctionPriority(groups[i].Code), sanctionPriority(groups[j].Code)
			if pi != pj {
				return pi < pj
			}
			return groups[i].Count > groups[j].Count
		})
	default: // sections
		sort.Slice(groups, func(i, j int) bool {
			if groups[i].HasFree != groups[j].HasFree {
				return groups[i].HasFree
			}
			if groups[i].Count != groups[j].Count {
				return groups[i].Count > groups[j].Count
			}
			return groups[i].NameFa < groups[j].NameFa
		})
	}
	if len(groups) > 100 {
		groups = groups[:100]
	}
	return groups
}

func filterSanctionGroups(groups []CountryGroup) []CountryGroup {
	var out []CountryGroup
	for _, g := range groups {
		if sanctionBypassCodes[g.Code] {
			out = append(out, g)
		}
	}
	return out
}

// --- fetching ---

// liveEntry mirrors one object of live_configs.json.
// Observed schema (2026-11-20): protocol, country, ping, raw_ping, uri,
// name, host, port. Only uri/country/name/host/port are used; ping is
// re-measured locally.
type liveEntry struct {
	Protocol string `json:"protocol"`
	Country  string `json:"country"`
	URI      string `json:"uri"`
	Name     string `json:"name"`
	Host     string `json:"host"`
	Port     int    `json:"port"`
}

func fetchLiveConfigs() []*ServerEntry {
	resp, err := httpClient.Get(liveConfigsURL)
	if err != nil {
		return nil
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return nil
	}
	var entries []liveEntry
	if err := json.NewDecoder(resp.Body).Decode(&entries); err != nil {
		return nil
	}
	var out []*ServerEntry
	for _, le := range entries {
		if le.URI == "" {
			continue
		}
		e, err := parseLink(strings.TrimSpace(le.URI))
		if err != nil {
			continue
		}
		if c := strings.TrimSpace(le.Country); c != "" {
			e.Country = c
			if e.CountryCode == "" {
				if code := codeForCountryName(c); code != "" {
					e.CountryCode = code
					e.CountryFa = faNameForCode[code]
					e.Flag = flagForCode(code)
				}
			}
		}
		out = append(out, e)
	}
	return out
}

// bundledServers parses the embedded snapshot (built at release time
// from live_configs.json) for first run with no cache and no network.
// Current shape is []liveEntry objects; a plain string array of share
// links is also accepted, so a snapshot regenerated in the old shape
// still works instead of silently yielding zero servers (1.1.48 bug:
// the file was a string array but this unmarshalled []liveEntry,
// errored, and returned nil).
func bundledServers() []*ServerEntry {
	var entries []liveEntry
	if err := json.Unmarshal(bundledServersJSON, &entries); err == nil {
		return parseBundledEntries(entries)
	}
	var links []string
	if err := json.Unmarshal(bundledServersJSON, &links); err != nil {
		return nil
	}
	var objs []liveEntry
	for _, ln := range links {
		objs = append(objs, liveEntry{URI: ln})
	}
	return parseBundledEntries(objs)
}

func parseBundledEntries(entries []liveEntry) []*ServerEntry {
	var out []*ServerEntry
	for _, le := range entries {
		if le.URI == "" {
			continue
		}
		if e, err := parseLink(strings.TrimSpace(le.URI)); err == nil {
			out = append(out, e)
		}
	}
	return out
}

// fetchExtraSources reads app_config.json's `config_sources` field when
// present. An unreachable file is treated as "no extra sources".
func fetchExtraSources() []string {
	resp, err := fastHTTPClient.Get(appConfigURL)
	if err != nil {
		return nil
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return nil
	}
	var cfg struct {
		ConfigSources []string `json:"config_sources"`
	}
	if err := json.NewDecoder(resp.Body).Decode(&cfg); err != nil {
		return nil
	}
	return cfg.ConfigSources
}

// fetchSubscription downloads a subscription file (base64-encoded or plain
// link lines), samples at most maxSample lines when maxSample > 0, and
// parses the links.
func fetchSubscription(url string, maxSample int) []*ServerEntry {
	resp, err := fastHTTPClient.Get(url)
	if err != nil {
		return nil
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return nil
	}
	body, err := io.ReadAll(io.LimitReader(resp.Body, 20<<20))
	if err != nil {
		return nil
	}
	text := strings.TrimSpace(string(body))
	if text == "" {
		return nil
	}
	// Try base64 first: the whole file may be one base64 blob.
	if decoded, err := decodeB64Flexible(text); err == nil {
		if s := strings.TrimSpace(string(decoded)); strings.Contains(s, "://") {
			text = s
		}
	}
	lines := strings.Split(text, "\n")
	var links []string
	for _, ln := range lines {
		ln = strings.TrimSpace(ln)
		if ln == "" {
			continue
		}
		// A line may itself be base64 of a single link.
		if !strings.Contains(ln, "://") {
			if decoded, err := decodeB64Flexible(ln); err == nil {
				if s := strings.TrimSpace(string(decoded)); strings.Contains(s, "://") {
					ln = s
				}
			}
		}
		if strings.Contains(ln, "://") {
			links = append(links, ln)
		}
	}
	if maxSample > 0 && len(links) > maxSample {
		links = strideSample(links, maxSample)
	}
	var out []*ServerEntry
	for _, ln := range links {
		if e, err := parseLink(ln); err == nil && e != nil {
			out = append(out, e)
		}
	}
	return out
}

// strideSample picks n evenly-spaced items so the sample covers the file.
func strideSample(in []string, n int) []string {
	out := make([]string, 0, n)
	step := float64(len(in)) / float64(n)
	for i := 0; i < n; i++ {
		out = append(out, in[int(float64(i)*step)])
	}
	return out
}

func entryID(uri string) string {
	sum := sha1.Sum([]byte(uri))
	return hex.EncodeToString(sum[:])[:16]
}

// pingEntriesDeadline TCP-connects to every host:port and returns the
// ones that answered with the measured latency, plus the ones the start
// deadline did not reach (unreached — NOT dead). When startDeadline is
// 0 there is no deadline: every candidate is attempted.
// Unmeasured configs (no ping yet) ARE shown, with ping "—"; only
// servers the sweep freshly proves dead are ever removed (1.1.49 —
// the old "no ping is NEVER shown" rule starved first launch).
func pingEntriesDeadline(in []*ServerEntry, timeout time.Duration, startDeadline time.Duration) (live, unreached []*ServerEntry) {
	start := time.Now()
	jobs := make(chan *ServerEntry)
	results := make(chan *ServerEntry)
	var wg sync.WaitGroup
	for i := 0; i < pingWorkers; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for e := range jobs {
				t0 := time.Now()
				conn, err := net.DialTimeout("tcp", net.JoinHostPort(e.Host, itoa(e.Port)), timeout)
				if err != nil {
					continue
				}
				_ = conn.Close()
				e.PingMs = time.Since(t0).Milliseconds()
				results <- e
			}
		}()
	}
	go func() {
		defer close(jobs)
		for _, e := range in {
			if e.Host == "" || e.Port == 0 {
				continue
			}
			if startDeadline > 0 && time.Since(start) > startDeadline {
				unreached = append(unreached, e)
				continue
			}
			jobs <- e
		}
	}()
	go func() {
		wg.Wait()
		close(results)
	}()
	for e := range results {
		live = append(live, e)
	}
	return live, unreached
}

func itoa(n int) string {
	if n == 0 {
		return "0"
	}
	neg := n < 0
	if neg {
		n = -n
	}
	var b [20]byte
	i := len(b)
	for n > 0 {
		i--
		b[i] = byte('0' + n%10)
		n /= 10
	}
	if neg {
		i--
		b[i] = '-'
	}
	return string(b[i:])
}

// decodeB64Flexible decodes standard, raw, URL-safe, or whitespace-padded
// base64.
func decodeB64Flexible(s string) ([]byte, error) {
	s = strings.Map(func(r rune) rune {
		if r == ' ' || r == '\n' || r == '\r' || r == '\t' {
			return -1
		}
		return r
	}, s)
	if m := len(s) % 4; m != 0 {
		s += strings.Repeat("=", 4-m)
	}
	for _, enc := range []*base64.Encoding{
		base64.StdEncoding, base64.URLEncoding, base64.RawStdEncoding, base64.RawURLEncoding,
	} {
		if b, err := enc.DecodeString(s); err == nil {
			return b, nil
		}
	}
	return nil, base64.CorruptInputError(0)
}
