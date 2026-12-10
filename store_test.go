package main

import (
	"encoding/json"
	"errors"
	"net/http"
	"testing"
)

// failingRoundTripper simulates a dead network: every HTTP request
// fails, so refreshFast must fall back to the bundled snapshot.
type failingRoundTripper struct{}

func (failingRoundTripper) RoundTrip(*http.Request) (*http.Response, error) {
	return nil, errors.New("simulated network failure")
}

func TestBundledServersParse(t *testing.T) {
	entries := bundledServers()
	if len(entries) < 200 {
		t.Fatalf("bundledServers() = %d entries, want >= 200", len(entries))
	}
	valid := 0
	for _, e := range entries {
		if validateEntry(e) == ValidationOK {
			valid++
		}
	}
	if valid < 150 {
		t.Errorf("only %d/%d bundled entries pass validation, want >= 150", valid, len(entries))
	}
}

func TestBundledServersLegacyStringArray(t *testing.T) {
	orig := bundledServersJSON
	defer func() { bundledServersJSON = orig }()
	links := []string{
		"vless://505997ba-cbdb-466e-a3ad-69c6a4553b38@151.101.25.242:443?security=tls&encryption=none&type=tcp#Test1",
		"trojan://pass123@1.2.3.4:443?sni=example.com#Test2",
	}
	data, err := json.Marshal(links)
	if err != nil {
		t.Fatal(err)
	}
	bundledServersJSON = data
	entries := bundledServers()
	if len(entries) != 2 {
		t.Fatalf("legacy string-array snapshot: bundledServers() = %d entries, want 2", len(entries))
	}
}

func TestApplyFreeFlagsProvisionalFill(t *testing.T) {
	// 25 unmeasured servers: the free-20 must still fill, so the
	// free tab is never empty on first launch.
	var list []*ServerEntry
	for i := 0; i < 25; i++ {
		list = append(list, &ServerEntry{ID: string(rune('a' + i)), PingMs: 0})
	}
	applyFreeFlags(list)
	free := 0
	for _, e := range list {
		if e.Free {
			free++
		}
	}
	if free != 20 {
		t.Errorf("unmeasured fill: %d free, want 20", free)
	}
	// 5 measured + 25 unmeasured: all 5 measured must be free, and
	// the total is still exactly 20.
	list = nil
	for i := 0; i < 5; i++ {
		list = append(list, &ServerEntry{ID: "m", PingMs: int64(10 + i)})
	}
	for i := 0; i < 25; i++ {
		list = append(list, &ServerEntry{ID: "u", PingMs: 0})
	}
	applyFreeFlags(list)
	free = 0
	measuredFree := 0
	for _, e := range list {
		if e.Free {
			free++
			if e.PingMs > 0 {
				measuredFree++
			}
		}
	}
	if free != 20 || measuredFree != 5 {
		t.Errorf("mixed fill: %d free (%d measured), want 20 (5 measured)", free, measuredFree)
	}
}

func TestRefreshFastNoNetworkPublishesBundled(t *testing.T) {
	// Isolate the disk cache so the store starts truly empty.
	t.Setenv("XDG_CONFIG_HOME", t.TempDir())
	origHTTP := httpClient
	origFast := fastHTTPClient
	defer func() { httpClient = origHTTP; fastHTTPClient = origFast }()
	httpClient = &http.Client{Transport: failingRoundTripper{}}
	fastHTTPClient = &http.Client{Transport: failingRoundTripper{}}

	s := &serverStore{}
	s.refreshFast()

	servers := s.getServers()
	if len(servers) < 150 {
		t.Fatalf("no-network refresh published %d servers, want >= 150 from the bundled snapshot", len(servers))
	}
	fetched, published, refreshErr, _ := s.refreshStatus()
	if refreshErr != "" {
		t.Errorf("refreshStatus error = %q, want empty (bundled fallback succeeded)", refreshErr)
	}
	if published != len(servers) {
		t.Errorf("refreshStatus published = %d, got %d servers", published, len(servers))
	}
	if fetched == 0 {
		t.Errorf("refreshStatus fetched = 0, want the bundled count")
	}
	free := 0
	for _, e := range servers {
		if e.Free {
			free++
		}
	}
	if free == 0 {
		t.Errorf("no free servers published on first launch — the free tab would be empty")
	}
}

func TestRefreshFastNoNetworkWithStoredCacheMergesBundled(t *testing.T) {
	// 1.1.50: the bundled fallback must apply whenever a refresh
	// fetches nothing — NOT only on first launch. A reboot (or a
	// stale/empty cache) leaves a non-empty stored list behind while
	// every source fails; the list must still gain the bundled
	// snapshot instead of staying at the stored few.
	t.Setenv("XDG_CONFIG_HOME", t.TempDir())
	origHTTP := httpClient
	origFast := fastHTTPClient
	defer func() { httpClient = origHTTP; fastHTTPClient = origFast }()
	httpClient = &http.Client{Transport: failingRoundTripper{}}
	fastHTTPClient = &http.Client{Transport: failingRoundTripper{}}

	seeded := []string{
		"vless://505997ba-cbdb-466e-a3ad-69c6a4553b38@151.101.25.242:443?security=tls&encryption=none&type=tcp#Seed1",
		"trojan://pass123@1.2.3.4:443?sni=example.com#Seed2",
	}
	s := &serverStore{}
	for _, uri := range seeded {
		e, err := parseLink(uri)
		if err != nil {
			t.Fatalf("parseLink(%q): %v", uri, err)
		}
		s.servers = append(s.servers, e)
	}
	s.refreshFast()

	servers := s.getServers()
	if len(servers) < 150 {
		t.Fatalf("no-network refresh with stored cache published %d servers, want >= 150 (bundled merged in)", len(servers))
	}
	for _, uri := range seeded {
		found := false
		for _, e := range servers {
			if e.URI == uri {
				found = true
				break
			}
		}
		if !found {
			t.Errorf("stored server %q lost after refresh — refresh must never shrink the list", uri)
		}
	}
	if _, _, refreshErr, _ := s.refreshStatus(); refreshErr != "" {
		t.Errorf("refreshStatus error = %q, want empty (bundled fallback succeeded)", refreshErr)
	}
}

func TestSweepNeverEmptiesListWhenNothingPings(t *testing.T) {
	// 1.1.50: a sweep round that proves NOTHING live proves the
	// measurement path is broken, not that every server died — it
	// must keep the list instead of emptying it seconds after a
	// refresh published it. Entries point at closed loopback ports,
	// so every ping fails fast (connection refused).
	t.Setenv("XDG_CONFIG_HOME", t.TempDir())
	s := &serverStore{}
	for i := 0; i < 5; i++ {
		uri := "vless://505997ba-cbdb-466e-a3ad-69c6a4553b38@127.0.0.1:" +
			itoa(59901+i) + "?security=tls&encryption=none&type=tcp#Dead"
		e, err := parseLink(uri)
		if err != nil {
			t.Fatalf("parseLink(%q): %v", uri, err)
		}
		s.servers = append(s.servers, e)
	}
	s.sweepStoredServers()
	if got := len(s.getServers()); got != 5 {
		t.Fatalf("sweep with 0 live kept %d servers, want all 5 (list must never be emptied by a failed measurement)", got)
	}
}
