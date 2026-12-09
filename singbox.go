// singbox.go — the tunnel core, embedded as a Go library.
//
// 1.1.48 replaces the xray.exe CHILD PROCESS with sing-box as a library
// inside vpn5g.exe (user order 2026-12-09 ~20:31: self-contained like
// other desktop VPN apps, no external binary). There is no separate
// sing-box.exe either — that would repeat the xray.exe problem — and no
// config file: the config is generated in-memory from the selected
// ServerEntry, parsed with sing-box's own JSON decoder, and handed to
// box.New/box.Start. The Program Files write problem disappears with
// the child process, and so does the firewall / missing-exe failure
// class: there is no exe to be missing or blocked.
//
// Config shape: mixed (HTTP+SOCKS) inbound on 127.0.0.1:10809 (the
// system proxy points here, as before), the selected server as the
// "proxy" outbound, direct for private IPs, block as fallback. Route
// final is the proxy. Traffic is counted in-process (see stats.go);
// no v2ray API service is needed.
//
// Documented limits of the port (sing-box 1.14.8 has no xhttp
// transport): xhttp links are mapped to the closest equivalent,
// httpupgrade. KCP has no sing-box transport and falls back to plain
// TCP — a server that only speaks KCP will fail and failover moves on.

package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net"
	"strings"
	"sync"
	"time"

	"github.com/sagernet/sing-box"
	"github.com/sagernet/sing-box/include"
	"github.com/sagernet/sing-box/option"
	singjson "github.com/sagernet/sing/common/json"
)

// coreRunner manages the embedded sing-box instance (at most one).
type coreRunner struct {
	mu       sync.Mutex
	instance *box.Box
	cancel   context.CancelFunc
}

func (r *coreRunner) start(e *ServerEntry) error {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.instance != nil {
		return errors.New("core already running")
	}
	cfg, err := buildSingBoxConfig(e)
	if err != nil {
		return err
	}
	ctx, cancel := context.WithCancel(include.Context(context.Background()))
	opts, err := singjson.UnmarshalExtendedContext[option.Options](ctx, cfg)
	if err != nil {
		cancel()
		return fmt.Errorf("parse sing-box config: %w", err)
	}
	instance, err := box.New(box.Options{Context: ctx, Options: opts})
	if err != nil {
		cancel()
		return fmt.Errorf("create sing-box: %w", err)
	}
	// Traffic accounting: register BEFORE Start (AppendTracker has no
	// lock; nothing routes yet at this point).
	instance.Router().AppendTracker(traffic)
	if err := instance.Start(); err != nil {
		// Start() already closed the instance on failure.
		cancel()
		return fmt.Errorf("start sing-box: %w", err)
	}
	// Confirm the mixed inbound is actually listening before reporting
	// success — a config the core accepted but cannot serve (e.g. port
	// taken) must fail here, not at verify time.
	deadline := time.Now().Add(2 * time.Second)
	for {
		conn, err := net.DialTimeout("tcp", "127.0.0.1:10809", 200*time.Millisecond)
		if err == nil {
			_ = conn.Close()
			break
		}
		if time.Now().After(deadline) {
			_ = instance.Close()
			cancel()
			return errors.New("sing-box inbound did not come up on 127.0.0.1:10809 (port busy?)")
		}
		time.Sleep(100 * time.Millisecond)
	}
	r.instance = instance
	r.cancel = cancel
	return nil
}

func (r *coreRunner) stop() {
	r.mu.Lock()
	instance := r.instance
	cancel := r.cancel
	r.instance = nil
	r.cancel = nil
	r.mu.Unlock()
	if instance != nil {
		_ = instance.Close()
	}
	if cancel != nil {
		cancel()
	}
}

func (r *coreRunner) running() bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	return r.instance != nil
}

// buildSingBoxConfig renders the full sing-box JSON config for one
// server, in-memory only (never written to disk).
func buildSingBoxConfig(e *ServerEntry) ([]byte, error) {
	proxy, err := singBoxOutbound(e)
	if err != nil {
		return nil, err
	}
	cfg := map[string]any{
		"log": map[string]any{"level": "warn"},
		"inbounds": []any{
			map[string]any{
				"type":        "mixed",
				"tag":         "mixed-in",
				"listen":      "127.0.0.1",
				"listen_port": proxyPort,
			},
		},
		"outbounds": []any{
			proxy,
			map[string]any{"type": "direct", "tag": "direct"},
			map[string]any{"type": "block", "tag": "blocked"},
		},
		"route": map[string]any{
			"rules": []any{
				map[string]any{
					"ip_cidr": []string{
						"10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16",
						"127.0.0.0/8", "::1/128", "fc00::/7", "fe80::/10",
					},
					"outbound": "direct",
				},
			},
			"final": "proxy",
		},
	}
	return json.Marshal(cfg)
}

// singBoxOutbound converts a ServerEntry's share link into a sing-box
// outbound object (as a generic JSON map, decoded by sing-box itself).
func singBoxOutbound(e *ServerEntry) (map[string]any, error) {
	if reason := validateEntry(e); reason != ValidationOK {
		return nil, fmt.Errorf("invalid server config (%s)", reason)
	}
	switch strings.ToLower(e.Protocol) {
	case "vless":
		out := map[string]any{
			"type":        "vless",
			"tag":         "proxy",
			"server":      e.Host,
			"server_port": e.Port,
			"uuid":        e.UUID,
		}
		if strings.TrimSpace(e.Flow) != "" {
			out["flow"] = e.Flow
		}
		if tls := singBoxTLS(e); tls != nil {
			out["tls"] = tls
		}
		if tr := singBoxTransport(e); tr != nil {
			out["transport"] = tr
		}
		return out, nil
	case "trojan":
		out := map[string]any{
			"type":        "trojan",
			"tag":         "proxy",
			"server":      e.Host,
			"server_port": e.Port,
			"password":    e.Password,
		}
		if tls := singBoxTLS(e); tls != nil {
			out["tls"] = tls
		}
		if tr := singBoxTransport(e); tr != nil {
			out["transport"] = tr
		}
		return out, nil
	case "vmess":
		sec := strings.ToLower(strings.TrimSpace(e.Method))
		switch sec {
		case "auto", "none", "zero", "aes-128-gcm", "chacha20-poly1305":
		default:
			sec = "auto"
		}
		out := map[string]any{
			"type":        "vmess",
			"tag":         "proxy",
			"server":      e.Host,
			"server_port": e.Port,
			"uuid":        e.UUID,
			"security":    sec,
			"alter_id":    e.AlterID,
		}
		if tls := singBoxTLS(e); tls != nil {
			out["tls"] = tls
		}
		if tr := singBoxTransport(e); tr != nil {
			out["transport"] = tr
		}
		return out, nil
	case "ss":
		return map[string]any{
			"type":        "shadowsocks",
			"tag":         "proxy",
			"server":      e.Host,
			"server_port": e.Port,
			"method":      e.Method,
			"password":    e.Password,
		}, nil
	}
	return nil, fmt.Errorf("unsupported scheme %q", e.Protocol)
}

// singBoxTLS builds the sing-box TLS object for an entry. The validator
// already rejected allowInsecure links, so "insecure" is never set here
// (sing-box removed that option entirely in recent cores — passing it
// would fail config load).
func singBoxTLS(e *ServerEntry) map[string]any {
	sec := strings.ToLower(strings.TrimSpace(e.Security))
	if sec != "tls" && sec != "reality" {
		return nil
	}
	tls := map[string]any{
		"enabled":     true,
		"server_name": firstNonEmpty(e.SNI, e.Host),
	}
	fp := firstNonEmpty(e.Fingerprint, "chrome")
	tls["utls"] = map[string]any{"enabled": true, "fingerprint": fp}
	if e.ALPN != "" {
		tls["alpn"] = splitComma(e.ALPN)
	}
	if sec == "reality" {
		tls["reality"] = map[string]any{
			"enabled":    true,
			"public_key": e.PBK,
			"short_id":   e.SID,
		}
	}
	return tls
}

// singBoxTransport maps the link's network to a sing-box V2Ray transport.
// Returns nil for plain TCP. xhttp has no sing-box transport: it is
// mapped to httpupgrade (closest equivalent, same path/Host semantics).
func singBoxTransport(e *ServerEntry) map[string]any {
	network := strings.ToLower(strings.TrimSpace(e.Network))
	path := firstNonEmpty(e.Path, "/")
	host := firstNonEmpty(e.HostHeader, e.Host)
	// TCP with an HTTP header (Xray headerType=http / vmess type=http).
	if network == "tcp" && strings.ToLower(strings.TrimSpace(e.HeaderType)) == "http" {
		network = "http"
	}
	switch network {
	case "ws":
		return map[string]any{
			"type": "ws", "path": path,
			"headers": map[string]any{"Host": host},
		}
	case "grpc":
		return map[string]any{
			"type": "grpc", "service_name": e.ServiceName,
		}
	case "http":
		return map[string]any{
			"type": "http", "path": path,
			"headers": map[string]any{"Host": host},
		}
	case "h2":
		// No h2 transport in sing-box; plain HTTP transport is the
		// closest fallback (same path/Host).
		return map[string]any{
			"type": "http", "path": path,
			"headers": map[string]any{"Host": host},
		}
	case "xhttp":
		return map[string]any{
			"type": "httpupgrade", "path": path,
			"headers": map[string]any{"Host": host},
		}
	}
	return nil
}

func splitComma(s string) []string {
	var out []string
	for _, p := range strings.Split(s, ",") {
		if p = strings.TrimSpace(p); p != "" {
			out = append(out, p)
		}
	}
	return out
}
