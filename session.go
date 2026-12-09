package main

import (
	"errors"
	"io"
	"log"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"time"
)

// session.go — the VPN session: embedded sing-box core + system proxy +
// tunnel verification + failover + session timer.
//
// Subscribers (and the gift tier while it lasts) have NO 30-minute cutoff
// and the full server pool; free users keep the 30-minute timer and the
// 20 fastest servers. A connect is only reported as connected after the
// tunnel is VERIFIED: the exit IP seen through the proxy must differ from
// the baseline IP (or, when no baseline could be fetched, the proxy must
// at least return a valid IP). On a failed verification the app fails over
// to the next server automatically (max 3 attempts, different country
// first) — it never reports a dead tunnel as connected.
//
// A live session is watched, too: a liveness watchdog re-verifies the
// tunnel every 30 s (core still running + exit IP still through the
// proxy). If the tunnel dies mid-session it fails over to the pre-selected
// standby config — the fastest allowed server in a different country,
// kept warm by selection only (no second core instance) — and status
// reports reconnecting=true while it works. The watchdog never fights
// the user: a manual disconnect, the 30-minute expiry, or the volume cap
// ends the session and the watchdog stops with it.

type connection struct {
	mu        sync.Mutex
	store     *serverStore
	auth      *authStore
	core      *coreRunner
	active    bool
	server    *ServerEntry
	standby   *ServerEntry // pre-selected next config (fastest allowed, different country)
	baseline  string       // direct (non-VPN) exit IP seen at connect time
	startedAt time.Time
	deadline  time.Time
	unlimited bool
	// reconnecting is true while the liveness watchdog is failing over;
	// /api/status exposes it so the UI can show «در حال اتصال مجدد…».
	reconnecting bool
	stopTimer    chan struct{}
	stopLiveness chan struct{}
}

func newConnection(s *serverStore, a *authStore) *connection {
	return &connection{store: s, auth: a, core: &coreRunner{}}
}

// allowedServers returns the servers this user may use: free = 20 fastest,
// gift = 100 fastest (Android GIFT_SERVER_COUNT), subscriber = the whole pool.
func (c *connection) allowedServers() []*ServerEntry {
	all := c.store.getServers()
	sub := subCache.get()
	if sub.active() && !sub.isGift() {
		return all
	}
	if sub.isGift() {
		if len(all) > 100 {
			return all[:100]
		}
		return all
	}
	var free []*ServerEntry
	for _, e := range all {
		if e.Free {
			free = append(free, e)
		}
	}
	return free
}

// autoCandidates is allowedServers filtered to the Safe Mode pin.
// Automatic picks use this; an explicit manual pick bypasses the pin
// (Android: a manual pick is never overridden).
func (c *connection) autoCandidates() []*ServerEntry {
	return filterByPin(c.allowedServers(), pinnedCountry())
}

func (c *connection) isAllowed(id string) bool {
	for _, e := range c.allowedServers() {
		if e.ID == id {
			return true
		}
	}
	return false
}

// fetchIP fetches the public IP, optionally through the local proxy.
func fetchIPVia(proxyURL string, timeout time.Duration) string {
	client := &http.Client{Timeout: timeout}
	if proxyURL != "" {
		tr := &http.Transport{Proxy: mustProxyURL(proxyURL)}
		client.Transport = tr
	}
	resp, err := client.Get("https://api.ipify.org")
	if err != nil {
		resp2, err2 := client.Get("https://api.ip.sb/ip")
		if err2 != nil {
			return ""
		}
		defer resp2.Body.Close()
		b, _ := io.ReadAll(io.LimitReader(resp2.Body, 64))
		return strings.TrimSpace(string(b))
	}
	defer resp.Body.Close()
	b, _ := io.ReadAll(io.LimitReader(resp.Body, 64))
	return strings.TrimSpace(string(b))
}

func mustProxyURL(raw string) func(*http.Request) (*url.URL, error) {
	u, err := url.Parse(raw)
	if err != nil {
		return nil
	}
	return func(*http.Request) (*url.URL, error) { return u, nil }
}

// verifyTunnel checks the tunnel really works: the exit IP through the
// proxy must differ from the baseline, or (no baseline) be a valid IP.
// Android parity (Vpn5gTunnelCheck): up to 3 rounds in a 25 s budget,
// 7 s per fetch, 500 ms between rounds, primary API then ipify fallback
// per round. A single 10 s fetch gave false negatives on slow servers.
func verifyTunnel(baseline string) bool {
	deadline := time.Now().Add(25 * time.Second)
	for round := 0; round < 3; round++ {
		seen := fetchIPVia("http://127.0.0.1:10809", 7*time.Second)
		if seen != "" {
			if baseline == "" {
				return true
			}
			if seen != baseline {
				return true
			}
		}
		if time.Now().After(deadline) {
			return false
		}
		time.Sleep(500 * time.Millisecond)
	}
	return false
}

// connectURI connects to a server built from a raw share link (used by the
// Chrome extension helper contract: the extension picked the server
// itself). The entry is verified the same way as a store server; on a
// failed verification it fails over to the fastest allowed store servers.
func (c *connection) connectURI(e *ServerEntry) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.active {
		c.disconnectLocked()
	}
	sub := subCache.get()
	baseline := fetchIPVia("", 5*time.Second)
	c.baseline = baseline
	candidates := []*ServerEntry{e}
	seen := map[string]bool{e.ID: true}
	for _, s := range c.autoCandidates() {
		if len(candidates) >= 3 {
			break
		}
		if seen[s.ID] {
			continue
		}
		seen[s.ID] = true
		candidates = append(candidates, s)
	}
	var lastErr error
	for _, cand := range candidates {
		if err := c.tryConnect(cand, sub); err != nil {
			lastErr = err
			log.Printf("connect to %s failed: %v", cand.Name, err)
			continue
		}
		if verifyTunnel(baseline) {
			log.Printf("connected to %s (%s, %dms) — tunnel verified", cand.Name, cand.Country, cand.PingMs)
			return nil
		}
		log.Printf("tunnel verification failed for %s, trying next", cand.Name)
		c.disconnectLocked()
		lastErr = errors.New("tunnel verification failed")
	}
	if lastErr == nil {
		lastErr = errors.New("could not connect")
	}
	return lastErr
}

// connect starts the tunnel to the given server (or, when id is "", the
// fastest allowed server). userInitiated marks a real user tap — only
// those count for the forced-ad rule.
func (c *connection) connect(id string, userInitiated bool) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.active {
		c.disconnectLocked()
	}
	// NOTE: connect attempts are counted once, in the /api/connect handler
	// (adGate.noteUserConnectAttempt) — never here, or a tap would count
	// twice and the forced-ad rule would fire early.
	sub := subCache.get()

	baseline := fetchIPVia("", 5*time.Second)
	c.baseline = baseline

	var first *ServerEntry
	if id != "" {
		first = c.store.getByID(id)
		if first == nil {
			return errors.New("server not found")
		}
		if !c.isAllowed(id) {
			return errors.New("vip")
		}
	} else {
		allowed := c.autoCandidates()
		if len(allowed) == 0 {
			if pinnedCountry() != "" {
				return errors.New("no server in the pinned country — try another country or turn Safe Mode off")
			}
			return errors.New("no server available")
		}
		first = allowed[0]
	}

	// Candidate order: the chosen server first, then the fastest allowed
	// servers (different country first), up to 3 attempts total.
	candidates := c.candidatesFor(first, nil)

	var lastErr error
	for _, e := range candidates {
		if err := c.tryConnect(e, sub); err != nil {
			lastErr = err
			log.Printf("connect to %s failed: %v", e.Name, err)
			continue
		}
		if verifyTunnel(baseline) {
			log.Printf("connected to %s (%s, %dms) — tunnel verified", e.Name, e.Country, e.PingMs)
			return nil
		}
		log.Printf("tunnel verification failed for %s, trying next", e.Name)
		c.disconnectLocked()
		lastErr = errors.New("tunnel verification failed")
	}
	if lastErr == nil {
		lastErr = errors.New("could not connect")
	}
	return lastErr
}

// candidatesFor orders the failover candidates: the given server first,
// then the fastest allowed servers (different country first), up to 3
// total. exclude (e.g. a just-died server) never appears in the list.
func (c *connection) candidatesFor(first *ServerEntry, exclude *ServerEntry) []*ServerEntry {
	candidates := []*ServerEntry{first}
	seen := map[string]bool{first.ID: true}
	if exclude != nil {
		seen[exclude.ID] = true
	}
	// Filler candidates are auto-picks, so the Safe Mode pin applies to
	// them (the manually chosen `first` is never overridden by the pin).
	pool := c.autoCandidates()
	for _, e := range pool {
		if len(candidates) >= 3 {
			break
		}
		if seen[e.ID] {
			continue
		}
		seen[e.ID] = true
		if e.Country != first.Country {
			candidates = append(candidates, e)
		}
	}
	for _, e := range pool {
		if len(candidates) >= 3 {
			break
		}
		if seen[e.ID] {
			continue
		}
		seen[e.ID] = true
		candidates = append(candidates, e)
	}
	return candidates
}

// selectStandby pre-selects the best next config: the fastest allowed
// server in a different country than the current one (or, failing that,
// the fastest other server). Selection only — no second core instance.
// Caller must hold c.mu.
func (c *connection) selectStandby() {
	c.standby = nil
	if c.server == nil {
		return
	}
	pool := c.autoCandidates()
	for _, e := range pool {
		if e.ID == c.server.ID {
			continue
		}
		if e.Country != c.server.Country {
			c.standby = e
			return
		}
	}
	for _, e := range pool {
		if e.ID != c.server.ID {
			c.standby = e
			return
		}
	}
}

func (c *connection) tryConnect(e *ServerEntry, sub subscriptionInfo) error {
	// The embedded core validates the config itself (validator.go) and
	// refuses invalid links with a reason — no outbound is built here.
	if err := c.core.start(e); err != nil {
		return err
	}
	if err := setSystemProxy(true); err != nil {
		c.core.stop()
		return err
	}
	c.active = true
	c.server = e
	c.startedAt = time.Now()
	c.unlimited = sub.active()
	// Keep the next config warm behind the current one so a mid-session
	// failure can fail over fast (see livenessWatchdog / failover).
	c.selectStandby()
	if c.unlimited {
		c.deadline = time.Time{}
	} else {
		c.deadline = c.startedAt.Add(sessionMinutes * time.Minute)
		c.stopTimer = make(chan struct{})
		go c.watchdog(c.stopTimer, c.deadline)
	}
	// Mid-session liveness watchdog: notices a dead tunnel (core died or
	// the config died) and fails over to the standby config.
	c.stopLiveness = make(chan struct{})
	go c.livenessWatchdog(c.stopLiveness)
	speeds.start()
	return nil
}

func (c *connection) watchdog(stop chan struct{}, deadline time.Time) {
	t := time.NewTimer(time.Until(deadline))
	defer t.Stop()
	select {
	case <-t.C:
		log.Println("30-minute session expired, auto-disconnecting")
		// The next user-initiated reconnect owes one fullscreen ad
		// (Android 30-minute reconnect rule).
		adGate.noteTimerExpiry()
		c.disconnect()
	case <-stop:
	}
}

// livenessWatchdog watches a live session: every 30 s it checks that
// the core is still running and the tunnel still verifies. On failure it
// fails over to the standby config. It stops the moment the session ends
// (manual disconnect, 30-minute expiry, volume cap) — it never resurrects
// a session the user (or the rules) ended. After a failover it returns:
// the recovered session has its own watchdog now.
func (c *connection) livenessWatchdog(stop chan struct{}) {
	t := time.NewTicker(30 * time.Second)
	defer t.Stop()
	for {
		select {
		case <-stop:
			return
		case <-t.C:
			if !c.isActive() {
				return
			}
			// Refresh the standby so it tracks server-list refreshes.
			c.mu.Lock()
			c.selectStandby()
			baseline := c.baseline
			c.mu.Unlock()
			if c.core.running() && verifyTunnel(baseline) {
				continue
			}
			// Confirm probe after 2 s before dropping a live session.
			time.Sleep(2 * time.Second)
			if !c.isActive() {
				return
			}
			if c.core.running() && verifyTunnel(baseline) {
				log.Printf("tunnel liveness recovered on confirm probe")
				continue
			}
			log.Printf("tunnel liveness check failed (confirmed) — failing over")
			c.failover()
			return
		}
	}
}

// failover switches a dead session to the standby config (then the
// fastest allowed servers, different country first), up to 3 attempts.
// It never fights the user: if the session was ended while it worked
// (manual disconnect, 30-minute expiry, volume cap), it stops at once
// and leaves the tunnel down. While it runs, status reports
// reconnecting=true so the UI can show «در حال اتصال مجدد…».
func (c *connection) failover() {
	c.mu.Lock()
	if !c.active {
		c.mu.Unlock()
		return
	}
	cur := c.server
	standby := c.standby
	baseline := c.baseline
	c.reconnecting = true
	// Stop the dead session's core/proxy now (like connect() does before
	// its candidate loop) — but keep reconnecting armed: the failover
	// owns the session until it succeeds or gives up.
	c.disconnectLocked()
	c.reconnecting = true
	c.mu.Unlock()

	// First candidate: the pre-selected standby; otherwise the fastest
	// allowed server other than the dead one.
	first := standby
	if first == nil || first.ID == cur.ID {
		first = nil
		for _, e := range c.autoCandidates() {
			if e.ID != cur.ID {
				first = e
				break
			}
		}
	}
	if first == nil {
		// No other server exists: stay disconnected.
		c.mu.Lock()
		c.reconnecting = false
		c.mu.Unlock()
		return
	}
	candidates := c.candidatesFor(first, cur)
	sub := subCache.get()
	var lastErr error
	for _, cand := range candidates {
		c.mu.Lock()
		// reconnecting is cleared only by an external session end
		// (disconnectLocked); if it is gone, the user (or a rule)
		// ended the session while we worked — stop at once.
		if !c.reconnecting {
			c.mu.Unlock()
			return
		}
		if err := c.tryConnect(cand, sub); err != nil {
			lastErr = err
			log.Printf("failover to %s failed: %v", cand.Name, err)
			c.mu.Unlock()
			continue
		}
		c.mu.Unlock()
		// Verification runs unlocked so /api/status keeps answering
		// (and can report reconnecting) mid-failover.
		if verifyTunnel(baseline) {
			c.mu.Lock()
			if c.active && c.server == cand && c.reconnecting {
				log.Printf("failed over to %s (%s, %dms) — tunnel verified", cand.Name, cand.Country, cand.PingMs)
				c.reconnecting = false
				c.selectStandby()
				c.mu.Unlock()
				return
			}
			// Session changed underneath us — stop, don't fight it.
			c.mu.Unlock()
			return
		}
		log.Printf("tunnel verification failed for %s, trying next", cand.Name)
		c.mu.Lock()
		if !c.reconnecting {
			// Session ended while we verified.
			c.mu.Unlock()
			return
		}
		c.disconnectLocked()
		c.reconnecting = true
		c.mu.Unlock()
		lastErr = errors.New("tunnel verification failed")
	}
	// All candidates failed: report disconnected.
	c.mu.Lock()
	c.disconnectLocked()
	c.reconnecting = false
	c.mu.Unlock()
	log.Printf("failover failed: all candidates dead (%v)", lastErr)
}

func (c *connection) disconnect() {
	c.mu.Lock()
	defer c.mu.Unlock()
	c.disconnectLocked()
}

// isActive reports whether the tunnel is currently up.
func (c *connection) isActive() bool {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.active
}

func (c *connection) disconnectLocked() {
	if c.stopTimer != nil {
		close(c.stopTimer)
		c.stopTimer = nil
	}
	if c.stopLiveness != nil {
		close(c.stopLiveness)
		c.stopLiveness = nil
	}
	speeds.stop()
	// Persist the volume ledger now: the stats poller is stopped and no
	// more usage will accrue for this session.
	usage.save()
	c.core.stop()
	_ = setSystemProxy(false)
	c.active = false
	c.server = nil
	c.standby = nil
	c.baseline = ""
	c.reconnecting = false
	c.unlimited = false
}

// status returns the JSON-friendly connection state.
func (c *connection) status() map[string]any {
	c.mu.Lock()
	defer c.mu.Unlock()
	sub := subCache.get()
	st := map[string]any{
		"connected":       c.active,
		"reconnecting":    c.reconnecting,
		"session_minutes": sessionMinutes,
		"unlimited":       c.unlimited,
		"subscriber":      sub.active() && !sub.isGift(),
		"gift":            sub.isGift(),
		"plan":            sub.Plan,
		"remaining_days":  sub.remainingDays(),
	}
	if c.active {
		st["server_id"] = c.server.ID
		st["server_name"] = c.server.Name
		st["country"] = c.server.Country
		st["protocol"] = c.server.Protocol
		st["ping_ms"] = c.server.PingMs
		st["started_at"] = c.startedAt.Format(time.RFC3339)
		if !c.unlimited {
			remaining := int(time.Until(c.deadline).Seconds())
			if remaining < 0 {
				remaining = 0
			}
			st["remaining_seconds"] = remaining
		}
	}
	sp := speeds.snapshot()
	st["speeds_available"] = sp.Available
	st["down_bps"] = sp.DownBps
	st["up_bps"] = sp.UpBps
	return st
}
