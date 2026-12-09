// stats.go — live tunnel speeds from the embedded sing-box core.
//
// The old code shelled out to `xray.exe api statsquery` once a second.
// There is no xray.exe anymore, so the engine counts traffic itself: a
// ConnectionTracker (the same hook sing-box's own v2rayapi StatsService
// uses) wraps every connection routed to the "proxy" outbound and counts
// bytes in both directions. Direction semantics match the old counters:
//   uplink   = bytes read from the local client (upload to the server)
//   downlink = bytes written back to the local client (download)
// The counters are cumulative for the engine process lifetime; the
// usage ledger re-bases whenever they move backwards (core restart),
// exactly as it did for Xray restarts. When the query fails the speeds
// are UNAVAILABLE — the UI shows "—", never a fake zero.

package main

import (
	"context"
	"net"
	"sync"
	"sync/atomic"
	"time"

	"github.com/sagernet/sing-box/adapter"
	tun "github.com/sagernet/sing-tun"
	"github.com/sagernet/sing/common/bufio"
	N "github.com/sagernet/sing/common/network"
)

// traffic is the process-wide byte counter for the "proxy" outbound.
// Registered on the sing-box router before Start (see singbox.go).
var traffic = &trafficTracker{}

type trafficTracker struct {
	up   atomic.Int64 // uplink: read from the local client
	down atomic.Int64 // downlink: written to the local client
}

var _ adapter.ConnectionTracker = (*trafficTracker)(nil)

func (t *trafficTracker) RoutedConnection(ctx context.Context, conn net.Conn, metadata adapter.InboundContext, matchedRule adapter.Rule, matchOutbound adapter.Outbound) net.Conn {
	if matchOutbound == nil || matchOutbound.Tag() != "proxy" {
		return conn
	}
	return bufio.NewInt64CounterConn(conn, []*atomic.Int64{&t.up}, []*atomic.Int64{&t.down})
}

func (t *trafficTracker) RoutedPacketConnection(ctx context.Context, conn N.PacketConn, metadata adapter.InboundContext, matchedRule adapter.Rule, matchOutbound adapter.Outbound) N.PacketConn {
	if matchOutbound == nil || matchOutbound.Tag() != "proxy" {
		return conn
	}
	return bufio.NewInt64CounterPacketConn(conn, []*atomic.Int64{&t.up}, nil, []*atomic.Int64{&t.down}, nil)
}

func (t *trafficTracker) RoutedFlow(ctx context.Context, metadata adapter.InboundContext, matchedRule adapter.Rule, matchOutbound adapter.Outbound) tun.FlowTracker {
	if matchOutbound == nil || matchOutbound.Tag() != "proxy" {
		return nil
	}
	return &trafficFlowTracker{t: t}
}

// totals returns cumulative (downlink, uplink) byte totals.
func (t *trafficTracker) totals() (down, up int64) {
	return t.down.Load(), t.up.Load()
}

type trafficFlowTracker struct {
	t *trafficTracker
}

var _ tun.FlowTracker = (*trafficFlowTracker)(nil)

func (f *trafficFlowTracker) AttachFlow(handle tun.FlowHandle)     {}
func (f *trafficFlowTracker) CountForward(n int)                   { f.t.up.Add(int64(n)) }
func (f *trafficFlowTracker) CountReverse(n int)                   { f.t.down.Add(int64(n)) }
func (f *trafficFlowTracker) FlowEstablished()                     {}
func (f *trafficFlowTracker) CloseFlow(reason tun.FlowCloseReason) {}

// --- speed sampling (same shape as before; only the source changed) ---

type speedSample struct {
	DownBps   int64     `json:"down_bps"`
	UpBps     int64     `json:"up_bps"`
	DownTotal int64     `json:"down_total"`
	UpTotal   int64     `json:"up_total"`
	Available bool      `json:"available"`
	UpdatedAt time.Time `json:"updated_at"`
}

type statsPoller struct {
	mu      sync.Mutex
	current speedSample
	stopCh  chan struct{}
	running bool
}

var speeds = &statsPoller{}

func (p *statsPoller) snapshot() speedSample {
	p.mu.Lock()
	defer p.mu.Unlock()
	return p.current
}

func (p *statsPoller) start() {
	p.mu.Lock()
	if p.running {
		p.mu.Unlock()
		return
	}
	p.running = true
	p.current = speedSample{}
	p.stopCh = make(chan struct{})
	stopCh := p.stopCh
	p.mu.Unlock()

	go func() {
		t := time.NewTicker(1 * time.Second)
		defer t.Stop()
		var lastDown, lastUp int64 = -1, -1
		var lastAt time.Time
		for {
			select {
			case <-stopCh:
				return
			case <-t.C:
				down, up := traffic.totals()
				now := time.Now()
				p.mu.Lock()
				s := speedSample{DownTotal: down, UpTotal: up, Available: true, UpdatedAt: now}
				if lastDown >= 0 && !lastAt.IsZero() {
					secs := now.Sub(lastAt).Seconds()
					if secs > 0 {
						s.DownBps = int64(float64(down-lastDown) / secs)
						s.UpBps = int64(float64(up-lastUp) / secs)
						if s.DownBps < 0 {
							s.DownBps = 0
						}
						if s.UpBps < 0 {
							s.UpBps = 0
						}
					}
				}
				p.current = s
				p.mu.Unlock()
				// Fold this tick into the volume ledger (Model B):
				// usage accrues only while the tunnel runs, from these
				// same real cumulative counters.
				usage.noteSample(subCache.get(), down, up)
				lastDown, lastUp, lastAt = down, up, now
			}
		}
	}()
}

func (p *statsPoller) stop() {
	p.mu.Lock()
	if !p.running {
		p.mu.Unlock()
		return
	}
	p.running = false
	close(p.stopCh)
	p.current = speedSample{}
	p.mu.Unlock()
}
