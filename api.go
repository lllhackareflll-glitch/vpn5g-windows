package main

import (
	"encoding/json"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"
)

const telegramBotURL = "https://t.me/VPN5G_IRBot"

// authErrorMessage translates the stable error keys auth.go returns
// into the Persian message the UI shows. Unknown keys fall back to a
// generic line — never a raw key.
func authErrorMessage(key string) string {
	switch key {
	case "invalid_email":
		return "ایمیل معتبر وارد کنید"
	case "not_gmail":
		return "ثبت‌نام فقط با ایمیل Gmail انجام می‌شود"
	case "weak_password":
		return "رمز عبور باید حداقل ۶ کاراکتر باشد"
	case "network_error":
		return "خطای شبکه — دوباره تلاش کنید"
	case "email_exists":
		return "این ایمیل قبلاً ثبت شده است؛ وارد شوید"
	case "ip_exists":
		return "با این اینترنت قبلاً یک حساب ساخته شده است؛ هر اینترنت فقط یک حساب"
	case "email_not_confirmed":
		return "ایمیل شما هنوز تایید نشده است؛ لینک تایید را در ایمیلت باز کنید"
	case "rate_limited":
		return "درخواست زیاد است — چند دقیقه دیگر تلاش کنید"
	case "registration_failed":
		return "ثبت حساب کامل نشد؛ وارد شوید یا دوباره تلاش کنید"
	case "invalid_credentials":
		return "ایمیل یا رمز عبور اشتباه است"
	case "login_failed":
		return "ورود ناموفق بود؛ دوباره تلاش کنید"
	case "signup_failed":
		return "ثبت‌نام انجام نشد؛ دوباره تلاش کنید"
	case "device_bound_elsewhere":
		return "این ایمیل روی دستگاه دیگری فعال است؛ روی این کامپیوتر با ایمیل دیگری وارد شوید"
	case "device_seats_full":
		return "ظرفیت دستگاه‌های این اشتراک تکمیل شده است"
	}
	return "خطایی رخ داد؛ دوباره تلاش کنید"
}

func buyURL(planID string) string {
	return telegramBotURL + "?start=buy_" + strings.TrimSpace(planID)
}

func writeJSON(w http.ResponseWriter, code int, v any) {
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(code)
	_ = json.NewEncoder(w).Encode(v)
}

func writeErr(w http.ResponseWriter, code int, msg string) {
	writeJSON(w, code, map[string]any{"ok": false, "error": msg})
}

func decodeJSON(r *http.Request, v any) error {
	defer r.Body.Close()
	return json.NewDecoder(r.Body).Decode(v)
}

// redeemedCodes remembers codes redeemed on this device (email + time) so
// the config-list fallback never activates the same code twice.
type redeemedStore struct {
	mu   sync.Mutex
	rows map[string]string
}

var redeemed = &redeemedStore{rows: map[string]string{}}

func redeemedFilePath() (string, error) {
	dir, err := appDataDir()
	if err != nil {
		return "", err
	}
	return filepath.Join(dir, "redeemed.json"), nil
}

func (s *redeemedStore) load() {
	p, err := redeemedFilePath()
	if err != nil {
		return
	}
	data, err := os.ReadFile(p)
	if err != nil {
		return
	}
	var m map[string]string
	if err := json.Unmarshal(data, &m); err == nil && m != nil {
		s.mu.Lock()
		s.rows = m
		s.mu.Unlock()
	}
}

func (s *redeemedStore) save() {
	s.mu.Lock()
	m := s.rows
	s.mu.Unlock()
	p, err := redeemedFilePath()
	if err != nil {
		return
	}
	_ = os.MkdirAll(filepath.Dir(p), 0o700)
	data, _ := json.Marshal(m)
	_ = os.WriteFile(p, data, 0o600)
}

func (s *redeemedStore) get(code string) (string, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	v, ok := s.rows[strings.ToUpper(strings.TrimSpace(code))]
	return v, ok
}

func (s *redeemedStore) set(code, email string) {
	s.mu.Lock()
	s.rows[strings.ToUpper(strings.TrimSpace(code))] = email
	s.mu.Unlock()
	s.save()
}

func planDays(planID string) int {
	for _, p := range remoteCfg.plans() {
		if p.ID == planID && p.Days > 0 {
			return p.Days
		}
	}
	switch planID {
	case "sub_1":
		return 30
	case "sub_3":
		return 90
	case "sub_6":
		return 180
	case "sub_12":
		return 360
	}
	return 0
}

func registerAPI(mux *http.ServeMux, store *serverStore, conn *connection, auth *authStore) {
	mux.HandleFunc("/api/status", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			writeErr(w, http.StatusMethodNotAllowed, "GET only")
			return
		}
		count, updatedAt, refreshing := store.status()
		st := conn.status()
		st["servers_count"] = count
		st["servers_updated_at"] = updatedAt.Format(time.RFC3339)
		st["servers_refreshing"] = refreshing
		st["version"] = appVersion
		st["volume_exceeded"] = usage.exceeded(subCache.get())
		st["update_available"] = upd.snapshot()["update_available"]
		st["latest_version"] = upd.snapshot()["latest_version"]
		writeJSON(w, http.StatusOK, st)
	})

	mux.HandleFunc("/api/config", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			writeErr(w, http.StatusMethodNotAllowed, "GET only")
			return
		}
		writeJSON(w, http.StatusOK, map[string]any{
			"version":         appVersion,
			"proxy_port":      proxyPort,
			"ui_port":         uiPort,
			"session_minutes": sessionMinutes,
			"free_limit":      freeLimit,
			"telegram":        telegramBotURL,
		})
	})

	// GET /api/device — this install's device fingerprint (Android
	// 1.1.44 parity): per-install random UUID, shown on the Account
	// tab with a copy button so the owner can report it for
	// single-device binding. Never cleared by sign-out.
	mux.HandleFunc("/api/device", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			writeErr(w, http.StatusMethodNotAllowed, "GET only")
			return
		}
		writeJSON(w, http.StatusOK, map[string]any{
			"device_id":   deviceStore.deviceID(),
			"device_type": deviceTypeComputer,
		})
	})

	mux.HandleFunc("/api/servers", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			writeErr(w, http.StatusMethodNotAllowed, "GET only")
			return
		}
		count, updatedAt, refreshing := store.status()
		rfFetched, rfPublished, rfErr, _ := store.refreshStatus()
		allowed := map[string]bool{}
		for _, e := range conn.allowedServers() {
			allowed[e.ID] = true
		}
		servers := store.getServers()
		out := make([]map[string]any, 0, len(servers))
		for _, e := range servers {
			out = append(out, map[string]any{
				"id": e.ID, "protocol": e.Protocol, "country": e.Country,
				"country_code": e.CountryCode, "country_fa": e.CountryFa,
				"flag": e.Flag,
				"name": e.Name, "uri": e.URI, "host": e.Host, "port": e.Port,
				"ping_ms": e.PingMs, "free": e.Free, "allowed": allowed[e.ID],
				"tls_proven": e.TLSProven,
			})
		}
		writeJSON(w, http.StatusOK, map[string]any{
			"servers":          out,
			"count":            count,
			"updated_at":       updatedAt.Format(time.RFC3339),
			"refreshing":       refreshing,
			"refresh_interval": "5m",
			// Last refresh outcome, so the UI can explain an empty
			// list instead of silently showing zero servers.
			"refresh": map[string]any{
				"fetched":   rfFetched,
				"published": rfPublished,
				"error":     rfErr,
			},
			// Android-style country sections for the servers UI.
			"groups":            store.countryGroups("sections"),
			"groups_premium":    store.countryGroups("premium"),
			"groups_sanctioned": store.countryGroups("sanctioned"),
		})
	})

	// POST /api/servers/refresh — manual fast refresh (Android fast
	// refresh, <=5 s budget): runs in the background; the cached list
	// stays visible while it works, then /api/servers shows the new one.
	mux.HandleFunc("/api/servers/refresh", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "POST only")
			return
		}
		go store.refreshFast()
		writeJSON(w, http.StatusOK, map[string]any{"ok": true, "refreshing": true})
	})

	// GET /api/safemode — Instagram Safe Mode state.
	// POST /api/safemode {"enabled": bool, "country": "DE"} — set it.
	// The pin only applies to subscribers; free/gift users see locked=true
	// and the pin is ignored (Android 1.1.43 item 7).
	mux.HandleFunc("/api/safemode", func(w http.ResponseWriter, r *http.Request) {
		if r.Method == http.MethodGet {
			sub := subCache.get()
			isSub := sub.active() && !sub.isGift()
			st := safeMode.get()
			writeJSON(w, http.StatusOK, map[string]any{
				"enabled": st.Enabled, "country": st.Country,
				"pinned": pinnedCountry(), "subscriber": isSub,
				"locked": !isSub,
			})
			return
		}
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "GET/POST only")
			return
		}
		var req struct {
			Enabled bool   `json:"enabled"`
			Country string `json:"country"`
		}
		if err := decodeJSON(r, &req); err != nil {
			writeErr(w, http.StatusBadRequest, "invalid request")
			return
		}
		country := normalizeCountryCode(req.Country)
		if req.Enabled && country == "" {
			// No country chosen: pin the default (current server's
			// country, else fastest real-probed, else fastest pinged).
			var cur *ServerEntry
			if st := conn.status(); st["connected"] == true {
				if id, ok := st["server_id"].(string); ok {
					cur = store.getByID(id)
				}
			}
			country = defaultCountryCode(store.getServers(), cur)
		}
		safeMode.set(req.Enabled, country)
		sub := subCache.get()
		isSub := sub.active() && !sub.isGift()
		writeJSON(w, http.StatusOK, map[string]any{
			"ok": true, "enabled": req.Enabled, "country": country,
			"pinned": pinnedCountry(), "subscriber": isSub,
			"locked": !isSub,
		})
	})

	// /api/connect — the local UI and the Chrome extension both use it.
	// Body: {"server_id": "..."} (local UI) or {"uri": "..."} (extension,
	// which picked the server itself) or {"via": "extension"} to skip the
	// helper's own ad gate (the extension shows its own interstitial).
	mux.HandleFunc("/api/connect", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "POST only")
			return
		}
		var req struct {
			ServerID string `json:"server_id"`
			URI      string `json:"uri"`
			Via      string `json:"via"`
		}
		if err := decodeJSON(r, &req); err != nil {
			writeErr(w, http.StatusBadRequest, "invalid request")
			return
		}
		sub := subCache.get()
		// Forced-ad gate (local UI only; the extension enforces its own ad).
		if req.Via != "extension" {
			if ad := pickAd(sub); ad != nil {
				writeJSON(w, http.StatusOK, map[string]any{
					"ok": false, "error": "ad_required", "ad": ad,
					"duration_seconds": ad.Duration,
				})
				return
			}
		}
		adGate.noteUserConnectAttempt()
		if req.URI != "" {
			e, err := parseLink(strings.TrimSpace(req.URI))
			if err != nil || e == nil {
				writeErr(w, http.StatusBadRequest, "invalid server link")
				return
			}
			if err := conn.connectURI(e); err != nil {
				if err.Error() == "vip" {
					writeJSON(w, http.StatusForbidden, map[string]any{
						"ok": false, "error": "vip",
						"message":  "This server is VIP. Get VIP in the Telegram bot.",
						"telegram": telegramBotURL,
					})
					return
				}
				writeErr(w, http.StatusInternalServerError, err.Error())
				return
			}
			writeJSON(w, http.StatusOK, map[string]any{"ok": true, "status": conn.status()})
			return
		}
		if req.ServerID == "" {
			// No server chosen: connect to the fastest allowed server.
			if err := conn.connect("", true); err != nil {
				writeErr(w, http.StatusInternalServerError, err.Error())
				return
			}
			writeJSON(w, http.StatusOK, map[string]any{"ok": true, "status": conn.status()})
			return
		}
		e := store.getByID(req.ServerID)
		if e == nil {
			writeErr(w, http.StatusNotFound, "server not found")
			return
		}
		if !conn.isAllowed(req.ServerID) {
			writeJSON(w, http.StatusForbidden, map[string]any{
				"ok": false, "error": "vip",
				"message":  "This server is VIP. Get VIP in the Telegram bot.",
				"telegram": telegramBotURL,
			})
			return
		}
		if err := conn.connect(req.ServerID, true); err != nil {
			writeErr(w, http.StatusInternalServerError, err.Error())
			return
		}
		writeJSON(w, http.StatusOK, map[string]any{"ok": true, "status": conn.status()})
	})

	mux.HandleFunc("/api/disconnect", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "POST only")
			return
		}
		conn.disconnect()
		writeJSON(w, http.StatusOK, map[string]any{"ok": true, "status": conn.status()})
	})

	// POST /api/quit — clean shutdown for the uninstaller (and the
	// Native Messaging host): disconnect the tunnel, then exit so the
	// installer/uninstaller can replace or remove the files. The server
	// only listens on 127.0.0.1, so this is loopback-only.
	mux.HandleFunc("/api/quit", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "POST only")
			return
		}
		writeJSON(w, http.StatusOK, map[string]any{"ok": true})
		// Flush the response first, then disconnect (stop the core, restore
		// the system proxy) and exit.
		go func() {
			time.Sleep(300 * time.Millisecond)
			conn.disconnect()
			os.Exit(0)
		}()
	})

	// GET /api/stats — live tunnel speeds (Chrome extension helper contract).
	// Unavailable speeds are reported as available=false; the UI shows "—",
	// never a fake zero.
	mux.HandleFunc("/api/stats", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			writeErr(w, http.StatusMethodNotAllowed, "GET only")
			return
		}
		sp := speeds.snapshot()
		st := conn.status()
		writeJSON(w, http.StatusOK, map[string]any{
			"connected":  st["connected"],
			"server_id":  st["server_id"],
			"down_bps":   sp.DownBps,
			"up_bps":     sp.UpBps,
			"down_total": sp.DownTotal,
			"up_total":   sp.UpTotal,
			"available":  sp.Available,
		})
	})

	// GET /api/subscription — the effective subscription (server truth
	// merged with the local cache). Refreshes from the server in the
	// background; never blocks the UI on a failed fetch.
	mux.HandleFunc("/api/subscription", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			writeErr(w, http.StatusMethodNotAllowed, "GET only")
			return
		}
		email := auth.signedInEmail()
		if email != "" {
			go auth.refreshSubscription()
		}
		sub := subCache.get()
		// Volume (Model B): cap from the server-published plan ("gb"),
		// usage from the real local tunnel counters. Nulls when the plan
		// has no cap — the UI shows «نامحدود», never a made-up number.
		vol := usage.snapshot(sub)
		var volumeGB, remainingGB, usagePct *float64
		if vol.Limited {
			g := vol.CapGB
			volumeGB = &g
			rg := float64(vol.RemainingBytes) / float64(bytesPerGB)
			remainingGB = &rg
			p := vol.Percent
			usagePct = &p
		}
		devStatus := auth.deviceStatus()
		writeJSON(w, http.StatusOK, map[string]any{
			"signed_in":       email != "",
			"email":           email,
			"device_ok":       devStatus == "",
			"device_status":   devStatus,
			"status":          sub.Status,
			"plan":            sub.Plan,
			"subscriber":      sub.active() && !sub.isGift(),
			"gift":            sub.isGift(),
			"remaining_days":  sub.remainingDays(),
			"expires_at":      sub.ExpiresAt.Format(time.RFC3339),
			"volume_limited":  vol.Limited,
			"volume_gb":       volumeGB,
			"used_bytes":      vol.UsedBytes,
			"used_gb":         float64(vol.UsedBytes) / float64(bytesPerGB),
			"remaining_gb":    remainingGB,
			"usage_percent":   usagePct,
			"volume_exceeded": vol.Exceeded,
		})
	})

	// GET /api/plans — subscription plans + prices from the server config.
	mux.HandleFunc("/api/plans", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			writeErr(w, http.StatusMethodNotAllowed, "GET only")
			return
		}
		plans := remoteCfg.plans()
		out := make([]map[string]any, 0, len(plans))
		for _, p := range plans {
			out = append(out, map[string]any{
				"id": p.ID, "days": p.Days, "price_toman": p.PriceToman,
				"name_fa": p.NameFa, "gb": p.GB, "buy_url": buyURL(p.ID),
			})
		}
		writeJSON(w, http.StatusOK, map[string]any{"plans": out})
	})

	// GET /api/announcement — the live admin announcement (or null).
	mux.HandleFunc("/api/announcement", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			writeErr(w, http.StatusMethodNotAllowed, "GET only")
			return
		}
		ann := remoteCfg.announcement()
		if ann == nil {
			writeJSON(w, http.StatusOK, map[string]any{"announcement": nil})
			return
		}
		writeJSON(w, http.StatusOK, map[string]any{"announcement": map[string]any{
			"id": ann.ID, "text": ann.Text, "image_url": ann.ImageURL, "link_url": ann.LinkURL,
		}})
	})

	// POST /api/redeem — register a purchased subscription code (Premium,
	// top of the screen) or a gift code (All Locations). Server-first:
	// validate_and_redeem_code; when the RPC is unavailable the published
	// config list is the fallback. Requires sign-in.
	mux.HandleFunc("/api/redeem", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "POST only")
			return
		}
		var req struct {
			Code string `json:"code"`
		}
		if err := decodeJSON(r, &req); err != nil || strings.TrimSpace(req.Code) == "" {
			writeErr(w, http.StatusBadRequest, "code required")
			return
		}
		email := auth.signedInEmail()
		if email == "" {
			writeErr(w, http.StatusUnauthorized, "ابتدا وارد حساب شوید")
			return
		}
		code := strings.ToUpper(strings.TrimSpace(req.Code))
		status, plan, expiresAt, available := auth.validateAndRedeemCode(code, email)
		if available {
			switch status {
			case "ok", "valid", "validated":
				sub := subscriptionFromServer(plan, expiresAt)
				subCache.set(sub)
				go auth.recordCodeRedemption(code, email)
				redeemed.set(code, email)
				// Unlock-all (user order 2026-12-10 ~01:51): after a
				// redeem, ALL servers must become active at once.
				// Force a server re-read right away and bind this
				// device, so the UI rebuilds its locks from the fresh
				// subscription instead of a stale cache (Android
				// publishRedeemed / refreshSubscriptionAfterRedeem).
				go bindDevice(email)
				auth.refreshSubscription()
				sub = subCache.get()
				writeJSON(w, http.StatusOK, map[string]any{
					"ok": true, "plan": sub.Plan, "status": sub.Status,
					"expires_at":       sub.ExpiresAt.Format(time.RFC3339),
					"remaining_days":   sub.remainingDays(),
					"servers_unlocked": sub.active(),
				})
				return
			case "unknown":
				writeErr(w, http.StatusNotFound, "چنین کدی وجود ندارد")
				return
			case "already_used":
				writeErr(w, http.StatusConflict, "این کد قبلاً استفاده شده است")
				return
			case "expired":
				writeErr(w, http.StatusGone, "این کد منقضی شده است")
				return
			case "exhausted":
				writeErr(w, http.StatusConflict, "ظرفیت این کد تکمیل شده است")
				return
			case "not_yours":
				writeErr(w, http.StatusForbidden, "این کد برای حساب دیگری صادر شده است")
				return
			case "device_mismatch":
				writeErr(w, http.StatusForbidden, "این ایمیل روی دستگاه دیگری فعال است؛ کد را روی همان دستگاه ثبت کنید")
				return
			}
		}
		// Fallback: the published config list.
		entry := remoteCfg.findCode(code)
		if entry == nil {
			writeErr(w, http.StatusNotFound, "چنین کدی وجود ندارد")
			return
		}
		if entry.ExpiresAt != "" {
			if exp := parseExpiresAt(entry.ExpiresAt); !exp.IsZero() && time.Now().After(exp) {
				writeErr(w, http.StatusGone, "این کد منقضی شده است")
				return
			}
		}
		if entry.RemainingUses <= 0 && entry.MaxUses > 0 {
			writeErr(w, http.StatusConflict, "ظرفیت این کد تکمیل شده است")
			return
		}
		if prev, ok := redeemed.get(code); ok && prev != email {
			writeErr(w, http.StatusForbidden, "این کد قبلاً با حساب دیگری فعال شده است")
			return
		}
		sub := subscriptionFromCode(entry)
		subCache.set(sub)
		redeemed.set(code, email)
		go auth.recordCodeRedemption(code, email)
		go bindDevice(email)
		auth.refreshSubscription()
		sub = subCache.get()
		writeJSON(w, http.StatusOK, map[string]any{
			"ok": true, "plan": sub.Plan, "status": sub.Status,
			"expires_at":       sub.ExpiresAt.Format(time.RFC3339),
			"remaining_days":   sub.remainingDays(),
			"servers_unlocked": sub.active(),
		})
	})

	// POST /api/ads/viewed — the interstitial countdown completed. Marks
	// the current connect attempt as ad-viewed (so the retry connects)
	// and records the impression + server view (best effort).
	mux.HandleFunc("/api/ads/viewed", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "POST only")
			return
		}
		var req struct {
			AdID string `json:"ad_id"`
		}
		_ = decodeJSON(r, &req)
		adGate.markAdViewed()
		// A watched ad pays the 30-minute reconnect debt, if any.
		adGate.clearReconnectAdDue()
		recordAdShown(req.AdID, auth.signedInEmail(), auth)
		writeJSON(w, http.StatusOK, map[string]any{"ok": true})
	})

	// GET /api/ads/startup — the gift ad for the startup flow (Android
	// 1.1.43): first ad after every app start, free users only, while
	// due (~5 s, 3 completed views per device). Null when nothing is due.
	mux.HandleFunc("/api/ads/startup", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			writeErr(w, http.StatusMethodNotAllowed, "GET only")
			return
		}
		ad := pickStartupGiftAd(subCache.get())
		if ad == nil {
			writeJSON(w, http.StatusOK, map[string]any{"ad": nil})
			return
		}
		writeJSON(w, http.StatusOK, map[string]any{
			"ad": ad, "duration_seconds": ad.Duration,
		})
	})

	// POST /api/ads/startup-viewed — the startup gift ad countdown
	// completed. Records the impression (towards the 3-view cap) but does
	// NOT mark the connect ad gate: the gift ad is not a connect ad.
	mux.HandleFunc("/api/ads/startup-viewed", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "POST only")
			return
		}
		var req struct {
			AdID string `json:"ad_id"`
		}
		_ = decodeJSON(r, &req)
		recordAdShown(req.AdID, auth.signedInEmail(), auth)
		writeJSON(w, http.StatusOK, map[string]any{"ok": true})
	})

	// POST /api/ads/click — a tap on the ad (text/image/button). Records
	// the click server-side (best effort). A tap never ends the countdown.
	mux.HandleFunc("/api/ads/click", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "POST only")
			return
		}
		var req struct {
			AdID string `json:"ad_id"`
		}
		_ = decodeJSON(r, &req)
		if req.AdID != "" {
			go auth.recordAdClick(req.AdID, auth.signedInEmail())
		}
		writeJSON(w, http.StatusOK, map[string]any{"ok": true})
	})

	// --- Auth (Supabase, password-only; OTP removed) ---
	mux.HandleFunc("/api/auth/signup", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "POST only")
			return
		}
		var req struct {
			Email    string `json:"email"`
			Password string `json:"password"`
		}
		if err := decodeJSON(r, &req); err != nil {
			writeErr(w, http.StatusBadRequest, "invalid request")
			return
		}
		if err := auth.signup(req.Email, req.Password); err != nil {
			writeErr(w, http.StatusUnauthorized, authErrorMessage(err.Error()))
			return
		}
		writeJSON(w, http.StatusOK, map[string]any{"ok": true, "email": auth.signedInEmail()})
	})

	mux.HandleFunc("/api/auth/login", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "POST only")
			return
		}
		var req struct {
			Email    string `json:"email"`
			Password string `json:"password"`
		}
		if err := decodeJSON(r, &req); err != nil {
			writeErr(w, http.StatusBadRequest, "invalid request")
			return
		}
		if err := auth.login(req.Email, req.Password); err != nil {
			writeErr(w, http.StatusUnauthorized, authErrorMessage(err.Error()))
			return
		}
		writeJSON(w, http.StatusOK, map[string]any{"ok": true, "email": auth.signedInEmail()})
	})

	mux.HandleFunc("/api/auth/recover", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "POST only")
			return
		}
		var req struct {
			Email string `json:"email"`
		}
		if err := decodeJSON(r, &req); err != nil {
			writeErr(w, http.StatusBadRequest, "invalid request")
			return
		}
		if err := sendRecoveryLink(req.Email); err != nil {
			writeErr(w, http.StatusInternalServerError, err.Error())
			return
		}
		writeJSON(w, http.StatusOK, map[string]any{
			"ok":   true,
			"note": "لینک بازنشانی به ایمیلت ارسال شد؛ آن را در مرورگر باز کن و رمز جدید را تعیین کن.",
		})
	})

	mux.HandleFunc("/api/auth/status", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			writeErr(w, http.StatusMethodNotAllowed, "GET only")
			return
		}
		email := auth.signedInEmail()
		writeJSON(w, http.StatusOK, map[string]any{"signed_in": email != "", "email": email})
	})

	mux.HandleFunc("/api/auth/logout", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "POST only")
			return
		}
		auth.logout()
		writeJSON(w, http.StatusOK, map[string]any{"ok": true})
	})

	// --- In-app update ---
	mux.HandleFunc("/api/update/check", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			writeErr(w, http.StatusMethodNotAllowed, "GET only")
			return
		}
		checkForUpdate(r.URL.Query().Get("force") == "1")
		writeJSON(w, http.StatusOK, upd.snapshot())
	})

	mux.HandleFunc("/api/update/status", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			writeErr(w, http.StatusMethodNotAllowed, "GET only")
			return
		}
		writeJSON(w, http.StatusOK, upd.snapshot())
	})

	mux.HandleFunc("/api/update/download", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "POST only")
			return
		}
		if err := startDownload(); err != nil {
			writeErr(w, http.StatusBadRequest, err.Error())
			return
		}
		writeJSON(w, http.StatusOK, map[string]any{"ok": true, "state": updateDownloading})
	})

	mux.HandleFunc("/api/update/apply", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			writeErr(w, http.StatusMethodNotAllowed, "POST only")
			return
		}
		if err := applyUpdate(); err != nil {
			writeErr(w, http.StatusBadRequest, err.Error())
			return
		}
		writeJSON(w, http.StatusOK, map[string]any{"ok": true, "restarting": true})
		// Exit promptly so the updater can replace the files. Flush the
		// response first, then disconnect (stop the core, restore proxy).
		go func() {
			time.Sleep(600 * time.Millisecond)
			conn.disconnect()
			os.Exit(0)
		}()
	})
}

// subscriptionFromServer builds the local subscription from a server-side
// validation result (plan + expires_at from the RPC).
func subscriptionFromServer(plan string, expiresAt time.Time) subscriptionInfo {
	if plan == "" {
		plan = "sub_12"
	}
	if expiresAt.IsZero() {
		days := planDays(plan)
		if days <= 0 {
			days = 30
		}
		expiresAt = time.Now().Add(time.Duration(days) * 24 * time.Hour)
	}
	return subscriptionInfo{Status: "active", Plan: plan, ExpiresAt: expiresAt}
}

// subscriptionFromCode builds the local subscription from a published
// config-list code entry (the fallback path).
func subscriptionFromCode(entry *codeRemote) subscriptionInfo {
	now := time.Now()
	if entry.Plan != "" {
		days := planDays(entry.Plan)
		if days <= 0 {
			days = 30
		}
		exp := now.Add(time.Duration(days) * 24 * time.Hour)
		if e := parseExpiresAt(entry.ExpiresAt); !e.IsZero() && e.Before(exp) {
			exp = e
		}
		return subscriptionInfo{Status: "active", Plan: entry.Plan, ExpiresAt: exp}
	}
	hours := entry.GiftHours
	if hours <= 0 && entry.GiftDays > 0 {
		hours = entry.GiftDays * 24
	}
	if hours <= 0 {
		hours = 24
	}
	exp := now.Add(time.Duration(hours) * time.Hour)
	if e := parseExpiresAt(entry.ExpiresAt); !e.IsZero() && e.Before(exp) {
		exp = e
	}
	return subscriptionInfo{Status: "gift", Plan: "gift", ExpiresAt: exp}
}
