// device.go — per-install device identity + server-side device binding
// (parity plan item 1, 1.1.48).
//
// Identity is a random UUID created on first run and stored next to the
// session file (NOT a hardware id, MAC or serial — privacy, and it
// survives nothing it shouldn't). The server is the authority: the app
// sends (email, device id, device_type="computer") to the bind_device
// RPC on login/signup and to get_subscription_status v3 on every
// subscription refresh. A normal single subscription stays one device
// only; a two-user subscription (device_seats=2, set by the bot sale
// flow) permits one phone seat + one computer seat, each its own
// panel/subscription. First-login-binds migration: a row with no
// binding yet is bound by the first device that logs in — no current
// user is locked out on first login; only the second device is blocked.
//
// taha1@gmail.com KEEPS THE PHONE (user decision 2026-12-10 ~01:51):
// the SQL seeds taha1 bound to phone, so a Windows login with taha1 is
// refused with bound_to_other_device and the computer must use a
// different email. No owner exemption is needed.

package main

import (
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"sync"
)

const deviceTypeComputer = "computer"

type deviceStoreT struct {
	mu sync.Mutex
	id string
}

var deviceStore = &deviceStoreT{}

func deviceIDFilePath() (string, error) {
	dir, err := appDataDir()
	if err != nil {
		return "", err
	}
	return filepath.Join(dir, "device-id"), nil
}

// deviceID returns the stable per-install UUID, creating it on first run.
func (d *deviceStoreT) deviceID() string {
	d.mu.Lock()
	defer d.mu.Unlock()
	if d.id != "" {
		return d.id
	}
	p, err := deviceIDFilePath()
	if err == nil {
		if data, err := os.ReadFile(p); err == nil {
			if id := strings.TrimSpace(string(data)); isValidUUID(id) {
				d.id = id
				return d.id
			}
		}
	}
	var b [16]byte
	if _, err := rand.Read(b[:]); err != nil {
		return ""
	}
	b[6] = (b[6] & 0x0f) | 0x40 // version 4
	b[8] = (b[8] & 0x3f) | 0x80 // variant 10
	id := hex.EncodeToString(b[0:4]) + "-" + hex.EncodeToString(b[4:6]) + "-" +
		hex.EncodeToString(b[6:8]) + "-" + hex.EncodeToString(b[8:10]) + "-" +
		hex.EncodeToString(b[10:16])
	d.id = id
	if p != "" {
		_ = os.MkdirAll(filepath.Dir(p), 0o700)
		_ = os.WriteFile(p, []byte(id), 0o600)
	}
	return d.id
}

// bindDeviceStatus is what bind_device returns.
type bindDeviceStatus string

const (
	bindOK                bindDeviceStatus = "ok" // already bound to this device
	bindBound             bindDeviceStatus = "bound"
	bindOtherDevice       bindDeviceStatus = "bound_to_other_device"
	bindSeatsFull         bindDeviceStatus = "seats_full"
	bindDeviceError       bindDeviceStatus = "error"
	bindDeviceUnavailable bindDeviceStatus = "unavailable" // RPC missing (old server): fail OPEN
)

// bindDevice asks the server to bind this email to this computer.
// Returns bindDeviceUnavailable when the RPC does not exist yet (the
// v3 SQL has not been run) — binding is then skipped, never blocking
// login on a server that does not know the RPC.
func bindDevice(email string) bindDeviceStatus {
	id := deviceStore.deviceID()
	if id == "" || email == "" {
		return bindDeviceError
	}
	code, body, err := supabasePost("/rest/v1/rpc/bind_device",
		map[string]string{"p_email": email, "p_device": id, "p_type": deviceTypeComputer}, "")
	if err != nil || code < 200 || code > 299 {
		return bindDeviceUnavailable
	}
	var out struct {
		Status string `json:"status"`
	}
	if err := json.Unmarshal(body, &out); err != nil {
		// The RPC may return a bare JSON string ("bound") instead of an object.
		var s string
		if err2 := json.Unmarshal(body, &s); err2 == nil {
			out.Status = s
		} else {
			return bindDeviceError
		}
	}
	switch strings.ToLower(strings.TrimSpace(out.Status)) {
	case "ok":
		return bindOK
	case "bound":
		return bindBound
	case "bound_to_other_device":
		return bindOtherDevice
	case "seats_full":
		return bindSeatsFull
	default:
		return bindDeviceError
	}
}
