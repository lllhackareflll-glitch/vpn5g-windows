package main

import (
	"archive/zip"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"os"
	"strings"
	"testing"
)

// writeZip creates a zip with the given entry names (empty contents).
func writeZip(path string, names []string) error {
	f, err := os.Create(path)
	if err != nil {
		return err
	}
	defer f.Close()
	w := zip.NewWriter(f)
	defer w.Close()
	for _, n := range names {
		fw, err := w.Create(n)
		if err != nil {
			return err
		}
		if _, err := fw.Write([]byte("x")); err != nil {
			return err
		}
	}
	return nil
}

func TestCompareVersions(t *testing.T) {
	cases := []struct {
		a, b string
		want int
	}{
		{"v1.0.1", "v1.0.0", 1},
		{"v1.0.0", "v1.0.0", 0},
		{"v2.0.0", "v1.9.9", 1},
		{"1.0.0", "v1.0.0", 0},
		{"v1.10.0", "v1.9.0", 1},
		{"v1.0.0-beta", "v1.0.0", 0},
		{"v0.9.9", "v1.0.0", -1},
	}
	for _, c := range cases {
		if got := compareVersions(c.a, c.b); got != c.want {
			t.Errorf("compareVersions(%q, %q) = %d, want %d", c.a, c.b, got, c.want)
		}
	}
}

func TestParseLinkVLESS(t *testing.T) {
	raw := "vless://505997ba-cbdb-466e-a3ad-69c6a4553b38@151.101.25.242:443?path=/x&security=tls&encryption=none&host=example.com&type=ws&sni=example.com#Test"
	e, err := parseLink(raw)
	if err != nil {
		t.Fatal(err)
	}
	if e.Protocol != "vless" || e.Host != "151.101.25.242" || e.Port != 443 {
		t.Errorf("unexpected entry: %+v", e)
	}
	out, err := singBoxOutbound(e)
	if err != nil {
		t.Fatal(err)
	}
	if out["type"] != "vless" {
		t.Errorf("outbound type = %v", out["type"])
	}
}

func TestParseLinkTrojan(t *testing.T) {
	raw := "trojan://pass123@1.2.3.4:443?sni=example.com#TrojanTest"
	e, err := parseLink(raw)
	if err != nil {
		t.Fatal(err)
	}
	if e.Protocol != "trojan" || e.Port != 443 {
		t.Errorf("unexpected entry: %+v", e)
	}
	if _, err := singBoxOutbound(e); err != nil {
		t.Fatal(err)
	}
}

func TestParseLinkSS(t *testing.T) {
	// ss://base64(aes-256-gcm:secret)@5.6.7.8:8388#SSTest
	raw := "ss://" + base64.StdEncoding.EncodeToString([]byte("aes-256-gcm:secret")) + "@5.6.7.8:8388#SSTest"
	e, err := parseLink(raw)
	if err != nil {
		t.Fatal(err)
	}
	if e.Protocol != "ss" || e.Host != "5.6.7.8" || e.Port != 8388 {
		t.Errorf("unexpected entry: %+v", e)
	}
	out, err := singBoxOutbound(e)
	if err != nil {
		t.Fatal(err)
	}
	if out["type"] != "shadowsocks" {
		t.Errorf("outbound type = %v", out["type"])
	}
}

func TestParseLinkVMess(t *testing.T) {
	payload, _ := json.Marshal(map[string]any{
		"v": "2", "ps": "VMTest", "add": "9.9.9.9", "port": "443",
		"id": "3786e67a-41eb-4b92-b31e-417e89493b93", "aid": "0",
		"net": "ws", "type": "none", "host": "example.com",
		"path": "/ws", "tls": "tls", "sni": "example.com",
	})
	raw := "vmess://" + base64.StdEncoding.EncodeToString(payload)
	e, err := parseLink(raw)
	if err != nil {
		t.Fatal(err)
	}
	if e.Protocol != "vmess" || e.Host != "9.9.9.9" || e.Port != 443 {
		t.Errorf("unexpected entry: %+v", e)
	}
	if _, err := singBoxOutbound(e); err != nil {
		t.Fatal(err)
	}
}

func TestNeutralName(t *testing.T) {
	// The label must not depend on the source remark in the fragment.
	a := neutralName("vless://id@1.2.3.4:443#@ChannelA")
	b := neutralName("vless://id@1.2.3.4:443#@ChannelB")
	c := neutralName("vless://id@1.2.3.4:443")
	if a != b || a != c {
		t.Errorf("neutralName depends on the fragment: %q vs %q vs %q", a, b, c)
	}
	// Deterministic per identity.
	if got := neutralName("vless://id@1.2.3.4:443"); got != a {
		t.Errorf("neutralName not deterministic: %q vs %q", got, a)
	}
	// The pool shows a mix of both forms.
	seen := map[string]bool{}
	for i := 0; i < 20; i++ {
		seen[neutralName(fmt.Sprintf("vless://id-%d@1.2.3.4:443", i))] = true
	}
	if len(seen) != 2 {
		t.Errorf("expected both name forms across 20 configs, got %v", seen)
	}
}

func TestParseLinkNameNeutralised(t *testing.T) {
	// No config may show a third-party name: every parsed link is
	// labelled with one of the two bot forms, whatever its remark says —
	// while the country still comes from the remark.
	cases := []struct{ raw, country, foreign string }{
		// vless fragment with a flag + @handle.
		{"vless://505997ba-cbdb-466e-a3ad-69c6a4553b38@151.101.25.242:80?security=none&encryption=none&type=ws#%F0%9F%87%B3%F0%9F%87%B1%20NL%20%7C%20%40Raydikalx%20%7C%20C59792", "Netherlands", "@Raydikalx"},
		// trojan fragment with a channel name.
		{"trojan://pass123@1.2.3.4:443?sni=example.com#NL%40Azaranv2ray", "Other", "Azaranv2ray"},
		// ss fragment.
		{"ss://" + base64.StdEncoding.EncodeToString([]byte("aes-256-gcm:secret")) + "@5.6.7.8:8388#%40SomeChannel", "Other", "SomeChannel"},
		// no remark at all: the host must not become the name either.
		{"vless://505997ba-cbdb-466e-a3ad-69c6a4553b38@151.101.25.242:80?security=none&encryption=none&type=ws", "Other", "151.101.25.242"},
	}
	for _, c := range cases {
		e, err := parseLink(c.raw)
		if err != nil {
			t.Fatalf("parseLink(%q): %v", c.raw, err)
		}
		if e.Name != "Telegram : VPN5G_IRBOT" && e.Name != "تلگرام | VPN5G_IRBOT" {
			t.Errorf("parseLink(%q): Name = %q, want one of the two bot forms", c.raw, e.Name)
		}
		if strings.Contains(e.Name, c.foreign) {
			t.Errorf("parseLink(%q): Name %q leaks the source name %q", c.raw, e.Name, c.foreign)
		}
		if e.Country != c.country {
			t.Errorf("parseLink(%q): Country = %q, want %q", c.raw, e.Country, c.country)
		}
		// Same link again: same label (deterministic).
		e2, err := parseLink(c.raw)
		if err != nil {
			t.Fatal(err)
		}
		if e2.Name != e.Name {
			t.Errorf("parseLink(%q): Name changed across parses: %q vs %q", c.raw, e.Name, e2.Name)
		}
	}
	// vmess ps with a channel name.
	payload, _ := json.Marshal(map[string]any{
		"v": "2", "ps": "🇩🇪 @SomeChannel | DE-01", "add": "9.9.9.9", "port": "443",
		"id": "3786e67a-41eb-4b92-b31e-417e89493b93", "aid": "0",
		"net": "ws", "type": "none", "host": "example.com",
		"path": "/ws", "tls": "tls", "sni": "example.com",
	})
	e, err := parseLink("vmess://" + base64.StdEncoding.EncodeToString(payload))
	if err != nil {
		t.Fatal(err)
	}
	if e.Name != "Telegram : VPN5G_IRBOT" && e.Name != "تلگرام | VPN5G_IRBOT" {
		t.Errorf("vmess: Name = %q, want one of the two bot forms", e.Name)
	}
	if strings.Contains(e.Name, "SomeChannel") {
		t.Errorf("vmess: Name %q leaks the source name", e.Name)
	}
	if e.Country != "Germany" {
		t.Errorf("vmess: Country = %q, want %q", e.Country, "Germany")
	}
}

func TestCountryFromRemark(t *testing.T) {
	cases := []struct{ remark, want string }{
		{"🇩🇪 Berlin", "Germany"},
		{"🇺🇸 USA", "USA"},
		{"🇫🇷 فرانسه", "France"},
		{"Germany - fast", "Germany"},
		{"Telegram @VPNcrackNET", "Other"},
		{"", "Other"},
	}
	for _, c := range cases {
		if got := countryFromRemark(c.remark); got != c.want {
			t.Errorf("countryFromRemark(%q) = %q, want %q", c.remark, got, c.want)
		}
	}
}

func TestVerifyUpdateZip(t *testing.T) {
	dir := t.TempDir()
	good := dir + "/good.zip"
	if err := writeZip(good, []string{"vpn5g.exe", "README.md"}); err != nil {
		t.Fatal(err)
	}
	if err := verifyUpdateZip(good); err != nil {
		t.Errorf("good zip rejected: %v", err)
	}
	bad := dir + "/bad.zip"
	if err := writeZip(bad, []string{"README.md"}); err != nil {
		t.Fatal(err)
	}
	if err := verifyUpdateZip(bad); err == nil {
		t.Errorf("zip without vpn5g.exe was accepted")
	}
	if err := verifyUpdateZip(dir + "/missing.zip"); err == nil {
		t.Errorf("missing zip was accepted")
	}
}

func TestParseSSQueryStripped(t *testing.T) {
	// ss://...@host:443?plugin=... must parse as port 443, not fail
	// Atoi("443?plugin=...").
	raw := "ss://" + base64.StdEncoding.EncodeToString([]byte("aes-256-gcm:secret")) +
		"@5.6.7.8:8388?plugin=obfs-local%3Bobfs%3Dhttp%3Bobfs-host%3Dexample.com#SSTest"
	e, err := parseLink(raw)
	if err != nil {
		t.Fatal(err)
	}
	if e.Host != "5.6.7.8" || e.Port != 8388 || e.Method != "aes-256-gcm" || e.Password != "secret" {
		t.Errorf("unexpected entry: %+v", e)
	}
}

func TestParseSSPercentEncodedUserinfo(t *testing.T) {
	// %3D%3D padding must be unescaped BEFORE the base64 decode, or
	// the decode fails and the link is dropped as "ss missing
	// method:password" (1.1.48 bug).
	b64 := base64.StdEncoding.EncodeToString([]byte("aes-256-gcm:s")) // ends with "=="
	if !strings.HasSuffix(b64, "==") {
		t.Fatalf("test fixture has no padding: %q", b64)
	}
	escaped := strings.ReplaceAll(b64, "=", "%3D")
	raw := "ss://" + escaped + "@5.6.7.8:8388#SSTest"
	e, err := parseLink(raw)
	if err != nil {
		t.Fatal(err)
	}
	if e.Method != "aes-256-gcm" || e.Password != "s" {
		t.Errorf("unexpected entry: method=%q password=%q", e.Method, e.Password)
	}
}

func TestParseLinkGRPCServiceName(t *testing.T) {
	// serviceName= wins; path= is only the fallback.
	raw := "vless://505997ba-cbdb-466e-a3ad-69c6a4553b38@1.2.3.4:443?security=tls&encryption=none&type=grpc&serviceName=my-service&path=/ignored#Test"
	e, err := parseLink(raw)
	if err != nil {
		t.Fatal(err)
	}
	if e.Network != "grpc" || e.ServiceName != "my-service" {
		t.Errorf("grpc serviceName = %q, want %q", e.ServiceName, "my-service")
	}
	raw2 := "vless://505997ba-cbdb-466e-a3ad-69c6a4553b38@1.2.3.4:443?security=tls&encryption=none&type=grpc&path=/only-path#Test"
	e2, err := parseLink(raw2)
	if err != nil {
		t.Fatal(err)
	}
	if e2.ServiceName != "/only-path" {
		t.Errorf("grpc serviceName fallback = %q, want %q", e2.ServiceName, "/only-path")
	}
}

func TestParseLinkVMessGRPCServiceName(t *testing.T) {
	payload, _ := json.Marshal(map[string]any{
		"v": "2", "ps": "VMTest", "add": "9.9.9.9", "port": "443",
		"id": "3786e67a-41eb-4b92-b31e-417e89493b93", "aid": "0",
		"net": "grpc", "type": "none", "host": "example.com",
		"path": "/p", "serviceName": "svc", "tls": "tls", "sni": "example.com",
	})
	e, err := parseLink("vmess://" + base64.StdEncoding.EncodeToString(payload))
	if err != nil {
		t.Fatal(err)
	}
	if e.ServiceName != "svc" {
		t.Errorf("vmess grpc serviceName = %q, want %q", e.ServiceName, "svc")
	}
}
