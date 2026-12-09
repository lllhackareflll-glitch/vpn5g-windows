package main

import "testing"

func TestPinnedCountrySubscriberOnly(t *testing.T) {
	// Subscriber: pin applies.
	subCache.set(subscriptionInfo{Status: "active", Plan: "sub_1"})
	safeMode.set(true, "de")
	if got := pinnedCountry(); got != "DE" {
		t.Errorf("subscriber pinnedCountry = %q, want DE", got)
	}
	// Free user: no pin even though the mode is ON in storage.
	subCache.set(subscriptionInfo{Status: "none"})
	if got := pinnedCountry(); got != "" {
		t.Errorf("free pinnedCountry = %q, want empty", got)
	}
	// Gift-only user: no pin either.
	subCache.set(subscriptionInfo{Status: "gift", Plan: "gift"})
	if got := pinnedCountry(); got != "" {
		t.Errorf("gift pinnedCountry = %q, want empty", got)
	}
	// Mode off: no pin for anyone.
	subCache.set(subscriptionInfo{Status: "active", Plan: "sub_1"})
	safeMode.set(false, "DE")
	if got := pinnedCountry(); got != "" {
		t.Errorf("disabled pinnedCountry = %q, want empty", got)
	}
	subCache.clear()
	safeMode.set(false, "")
}

func TestFilterByPin(t *testing.T) {
	servers := []*ServerEntry{
		{ID: "1", CountryCode: "DE"},
		{ID: "2", CountryCode: "US"},
		{ID: "3", CountryCode: "DE"},
		{ID: "4", CountryCode: ""},
	}
	if got := filterByPin(servers, ""); len(got) != 4 {
		t.Errorf("no pin: got %d, want 4", len(got))
	}
	got := filterByPin(servers, "DE")
	if len(got) != 2 || got[0].ID != "1" || got[1].ID != "3" {
		t.Errorf("pin DE: got %v", got)
	}
	// Manual picks are never overridden by the filter itself — the
	// filter only applies to auto-picks (checked by callers).
}

func TestDefaultCountryCode(t *testing.T) {
	servers := []*ServerEntry{
		{ID: "1", CountryCode: "US", PingMs: 120},
		{ID: "2", CountryCode: "DE", PingMs: 80, TLSProven: true},
		{ID: "3", CountryCode: "FR", PingMs: 50},
	}
	// Current server's country wins.
	if got := defaultCountryCode(servers, servers[0]); got != "US" {
		t.Errorf("current = %q, want US", got)
	}
	// Else fastest TLS-proven.
	if got := defaultCountryCode(servers, nil); got != "DE" {
		t.Errorf("tls-proven = %q, want DE", got)
	}
	// Else fastest pinged.
	plain := []*ServerEntry{
		{ID: "1", CountryCode: "US", PingMs: 120},
		{ID: "2", CountryCode: "FR", PingMs: 50},
	}
	if got := defaultCountryCode(plain, nil); got != "FR" {
		t.Errorf("fastest pinged = %q, want FR", got)
	}
	if got := defaultCountryCode(nil, nil); got != "" {
		t.Errorf("empty = %q, want empty", got)
	}
}

func TestParseRegistrationKinds(t *testing.T) {
	k := parseRegistrationKinds(`[{"kind":"email"}]`)
	if k == nil || !k["email"] || k["ip"] {
		t.Errorf("email kind: %v", k)
	}
	k = parseRegistrationKinds(`[{"kind":"ip"},{"kind":"email"}]`)
	if k == nil || !k["email"] || !k["ip"] {
		t.Errorf("both kinds: %v", k)
	}
	if k := parseRegistrationKinds(`[]`); k == nil || len(k) != 0 {
		t.Errorf("empty array: %v", k)
	}
	// Unparseable -> nil (fail CLOSED).
	if k := parseRegistrationKinds(`not json`); k != nil {
		t.Errorf("garbage: %v", k)
	}
	if k := parseRegistrationKinds(`{"kind":"email"}`); k != nil {
		t.Errorf("object, not array: %v", k)
	}
}

func TestCheckSignupEmail(t *testing.T) {
	if got := checkSignupEmail("User@Gmail.com"); got != "" {
		t.Errorf("valid gmail: %q", got)
	}
	if got := checkSignupEmail("user@yahoo.com"); got != "not_gmail" {
		t.Errorf("yahoo: %q", got)
	}
	if got := checkSignupEmail("user@mailinator.com"); got != "invalid_email" {
		t.Errorf("disposable: %q", got)
	}
	if got := checkSignupEmail("not-an-email"); got != "invalid_email" {
		t.Errorf("bad format: %q", got)
	}
	if got := checkSignupEmail("a b@gmail.com"); got != "invalid_email" {
		t.Errorf("space: %q", got)
	}
}
