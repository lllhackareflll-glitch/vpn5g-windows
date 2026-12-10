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
