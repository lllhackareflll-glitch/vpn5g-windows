package main

import (
	"crypto/sha1"
	"encoding/json"
	"errors"
	"fmt"
	"net/url"
	"strconv"
	"strings"
)

// parseLink parses a VLESS / VMess / Trojan / Shadowsocks share link into a
// ServerEntry. Country is derived from the remark's flag emoji or name.
// Validation fields (UUID, security, SNI, Reality keys, network, ...) are
// filled in too — validator.go drops links the core would refuse.
func parseLink(raw string) (*ServerEntry, error) {
	raw = strings.TrimSpace(raw)
	u, err := url.Parse(raw)
	if err != nil {
		return nil, err
	}
	remark, _ := url.PathUnescape(u.Fragment)
	countryCode := countryCodeFromRemark(remark)

	switch strings.ToLower(u.Scheme) {
	case "vless", "trojan":
		host := u.Hostname()
		port, _ := strconv.Atoi(u.Port())
		if host == "" || port == 0 {
			return nil, errors.New("missing host/port")
		}
		q := u.Query()
		security := firstNonEmpty(q.Get("security"), "none")
		if strings.ToLower(u.Scheme) == "trojan" && q.Get("security") == "" {
			security = "tls"
		}
		password, _ := u.User.Password()
		if password == "" {
			password = u.User.Username()
		}
		network := firstNonEmpty(q.Get("type"), "tcp")
		serviceName := ""
		if strings.ToLower(network) == "grpc" {
			// Android's parser reads serviceName; live links carry
			// serviceName= and (almost) never path= for gRPC.
			serviceName = firstNonEmpty(q.Get("serviceName"), q.Get("path"))
		}
		return &ServerEntry{
			ID:          entryID(raw),
			Protocol:    strings.ToLower(u.Scheme),
			Country:     countryFromRemark(remark),
			CountryCode: countryCode,
			CountryFa:   faNameForCode[countryCode],
			Flag:        flagForCode(countryCode),
			Name:        neutralName(raw),
			URI:         raw,
			Host:        host,
			Port:        port,
			UUID:        u.User.Username(),
			Password:    password,
			Security:    security,
			SNI:         firstNonEmpty(q.Get("sni"), host),
			PBK:         q.Get("pbk"),
			SID:         q.Get("sid"),
			Network:     network,
			ServiceName: serviceName,
			Path:        q.Get("path"),
			HeaderType:  q.Get("headerType"),
			HostHeader:  firstNonEmpty(q.Get("host"), host),
			Fingerprint: firstNonEmpty(q.Get("fp"), "chrome"),
			ALPN:        q.Get("alpn"),
			Insecure:    q.Get("allowInsecure") == "1" || q.Get("insecure") == "1",
			Encryption:  firstNonEmpty(q.Get("encryption"), "none"),
			Flow:        q.Get("flow"),
		}, nil
	case "vmess":
		vm, err := parseVMess(raw)
		if err != nil {
			return nil, err
		}
		if vm.Add == "" || vm.PortNum() == 0 {
			return nil, errors.New("vmess missing host/port")
		}
		security := "none"
		if vm.TLS != "" && vm.TLS != "none" {
			security = "tls"
		}
		network := firstNonEmpty(vm.Net, "tcp")
		serviceName := ""
		if strings.ToLower(network) == "grpc" {
			serviceName = firstNonEmpty(vm.ServiceName, vm.Path)
		}
		return &ServerEntry{
			ID:          entryID(raw),
			Protocol:    "vmess",
			Country:     countryFromRemark(vm.Ps),
			CountryCode: countryCodeFromRemark(vm.Ps),
			CountryFa:   faNameForCode[countryCodeFromRemark(vm.Ps)],
			Flag:        flagForCode(countryCodeFromRemark(vm.Ps)),
			Name:        neutralName(raw),
			URI:         raw,
			Host:        vm.Add,
			Port:        vm.PortNum(),
			UUID:        vm.ID,
			Method:      firstNonEmpty(vm.Scy, "auto"),
			Security:    security,
			SNI:         firstNonEmpty(vm.SNI, vm.Host, vm.Add),
			Network:     network,
			ServiceName: serviceName,
			Path:        vm.Path,
			HeaderType:  vm.Type,
			HostHeader:  firstNonEmpty(vm.Host, vm.Add),
			Fingerprint: firstNonEmpty(vm.FP, "chrome"),
			ALPN:        vm.Alpn,
			AlterID:     vm.AidNum(),
		}, nil
	case "ss":
		host, port, method, password, err := parseSS(raw)
		if err != nil {
			return nil, err
		}
		return &ServerEntry{
			ID:          entryID(raw),
			Protocol:    "ss",
			Country:     countryFromRemark(remark),
			CountryCode: countryCode,
			CountryFa:   faNameForCode[countryCode],
			Flag:        flagForCode(countryCode),
			Name:        neutralName(raw),
			URI:         raw,
			Host:        host,
			Port:        port,
			Password:    password,
			Method:      method,
			Security:    "none",
			Network:     "tcp",
		}, nil
	}
	return nil, fmt.Errorf("unsupported scheme %q", u.Scheme)
}

// neutralName is the only display name a config may ever show: one of
// "Telegram : VPN5G_IRBOT" / "تلگرام | VPN5G_IRBOT", picked
// deterministically per config — a hash of the URI without its fragment —
// so the same server keeps the same label across refreshes while the
// pool shows a mix of both forms. Source remarks carry third-party
// channel/source names (@handles, e.g. "NL NL | @Raydikalx | C59792");
// only the bot's own name may appear. The remark is still used for
// country derivation (countryFromRemark) and the URI is stored untouched,
// so the connection itself never changes.
func neutralName(uri string) string {
	// The label must not depend on the source remark in the fragment.
	if i := strings.Index(uri, "#"); i >= 0 {
		uri = uri[:i]
	}
	sum := sha1.Sum([]byte(uri))
	if sum[0]%2 == 0 {
		return "Telegram : VPN5G_IRBOT"
	}
	return "تلگرام | VPN5G_IRBOT"
}

// vmessJSON is the decoded vmess:// payload. Port/Aid may be string or number.
type vmessJSON struct {
	Add  string          `json:"add"`
	Port json.RawMessage `json:"port"`
	ID   string          `json:"id"`
	Aid  json.RawMessage `json:"aid"`
	Net  string          `json:"net"`
	Type string          `json:"type"`
	Host string          `json:"host"`
	Path string          `json:"path"`
	// serviceName is the gRPC service name when present; Path is the
	// fallback (same rule as the vless/trojan branch above).
	ServiceName string `json:"serviceName"`
	TLS         string `json:"tls"`
	SNI         string `json:"sni"`
	FP          string `json:"fp"`
	Ps          string `json:"ps"`
	Alpn        string `json:"alpn"`
	Scy         string `json:"scy"`
}

func (v *vmessJSON) PortNum() int { return rawPort(v.Port) }
func (v *vmessJSON) AidNum() int  { return rawPort(v.Aid) }

func rawPort(raw json.RawMessage) int {
	if len(raw) == 0 {
		return 0
	}
	var n int
	if err := json.Unmarshal(raw, &n); err == nil {
		return n
	}
	var s string
	if err := json.Unmarshal(raw, &s); err == nil {
		n, _ := strconv.Atoi(strings.TrimSpace(s))
		return n
	}
	return 0
}

func parseVMess(raw string) (*vmessJSON, error) {
	rest := strings.TrimPrefix(raw, "vmess://")
	if i := strings.Index(rest, "#"); i >= 0 {
		rest = rest[:i]
	}
	decoded, err := decodeB64Flexible(strings.TrimSpace(rest))
	if err != nil {
		return nil, err
	}
	var vm vmessJSON
	if err := json.Unmarshal(decoded, &vm); err != nil {
		return nil, err
	}
	vm.Port = json.RawMessage(strconv.Itoa(vm.PortNum()))
	vm.Aid = json.RawMessage(strconv.Itoa(vm.AidNum()))
	return &vm, nil
}

// parseSS handles ss:// forms:
//
//	ss://base64(method:password)@host:port#remark
//	ss://base64(method:password@host:port)#remark
//	ss://method:password@host:port#remark
func parseSS(raw string) (host string, port int, method, password string, err error) {
	rest := strings.TrimPrefix(raw, "ss://")
	if i := strings.Index(rest, "#"); i >= 0 {
		rest = rest[:i]
	}
	// A query (?plugin=...) trails host:port — strip it before any
	// parsing, or splitHostPort chokes on "443?plugin=...".
	if i := strings.Index(rest, "?"); i >= 0 {
		rest = rest[:i]
	}
	if at := strings.LastIndex(rest, "@"); at >= 0 {
		userinfo := rest[:at]
		hostport := rest[at+1:]
		// Unescape FIRST: %3D%3D padding must become "==" before the
		// base64 decode, or the decode fails and the link is dropped
		// with "ss missing method:password".
		if u, uerr := url.PathUnescape(userinfo); uerr == nil {
			userinfo = u
		}
		if decoded, derr := decodeB64Flexible(userinfo); derr == nil && strings.Contains(string(decoded), ":") {
			userinfo = string(decoded)
		}
		i := strings.Index(userinfo, ":")
		if i < 0 {
			return "", 0, "", "", errors.New("ss missing method:password")
		}
		method, password = userinfo[:i], userinfo[i+1:]
		host, port, err = splitHostPort(hostport)
		return host, port, method, password, err
	}
	decoded, derr := decodeB64Flexible(rest)
	if derr != nil {
		return "", 0, "", "", derr
	}
	s := string(decoded)
	at := strings.LastIndex(s, "@")
	if at < 0 {
		return "", 0, "", "", errors.New("ss missing @")
	}
	userinfo := s[:at]
	i := strings.Index(userinfo, ":")
	if i < 0 {
		return "", 0, "", "", errors.New("ss missing method:password")
	}
	method, password = userinfo[:i], userinfo[i+1:]
	host, port, err = splitHostPort(s[at+1:])
	return host, port, method, password, err
}

func splitHostPort(hostport string) (string, int, error) {
	// Defensive: strip any trailing query/fragment a caller missed
	// ("443?plugin=..." must parse as port 443).
	if i := strings.IndexAny(hostport, "?#"); i >= 0 {
		hostport = hostport[:i]
	}
	hostport = strings.Trim(hostport, "[]")
	// Last colon separates the port (handles IPv6 in brackets too).
	i := strings.LastIndex(hostport, ":")
	if i < 0 {
		return "", 0, errors.New("missing port")
	}
	port, err := strconv.Atoi(hostport[i+1:])
	if err != nil {
		return "", 0, err
	}
	return strings.Trim(hostport[:i], "[]"), port, nil
}

// ---------------------------------------------------------------------------
// Country derivation from remark
// ---------------------------------------------------------------------------

// flagToCountry maps ISO codes (from flag emoji regional indicators) to names.
var flagToCountry = map[string]string{
	"US": "USA", "DE": "Germany", "FR": "France", "NL": "Netherlands",
	"GB": "UK", "CA": "Canada", "JP": "Japan", "SG": "Singapore",
	"TR": "Turkey", "IR": "Iran", "AE": "UAE", "FI": "Finland",
	"SE": "Sweden", "CH": "Switzerland", "PL": "Poland", "RU": "Russia",
	"IN": "India", "KR": "South Korea", "AU": "Australia", "BR": "Brazil",
	"IT": "Italy", "ES": "Spain", "AT": "Austria", "NO": "Norway",
	"DK": "Denmark", "LT": "Lithuania", "LV": "Latvia", "EE": "Estonia",
	"RO": "Romania", "BG": "Bulgaria", "HK": "Hong Kong", "TW": "Taiwan",
	"TH": "Thailand", "VN": "Vietnam", "MY": "Malaysia", "ID": "Indonesia",
	"PH": "Philippines", "ZA": "South Africa", "MX": "Mexico", "AR": "Argentina",
	"CL": "Chile", "CO": "Colombia", "PE": "Peru", "UA": "Ukraine",
	"GR": "Greece", "PT": "Portugal", "IE": "Ireland", "CZ": "Czechia",
	"HU": "Hungary", "HR": "Croatia", "RS": "Serbia", "IL": "Israel",
	"SA": "Saudi Arabia", "QA": "Qatar", "KW": "Kuwait", "BH": "Bahrain",
	"OM": "Oman", "JO": "Jordan", "LB": "Lebanon", "EG": "Egypt",
	"NG": "Nigeria", "KE": "Kenya", "MA": "Morocco", "TN": "Tunisia",
	"AL": "Albania", "MK": "Macedonia", "BA": "Bosnia", "GE": "Georgia",
	"AM": "Armenia", "AZ": "Azerbaijan", "KZ": "Kazakhstan", "UZ": "Uzbekistan",
	"MN": "Mongolia", "NP": "Nepal", "LK": "Sri Lanka", "BD": "Bangladesh",
	"PK": "Pakistan", "KH": "Cambodia", "LA": "Laos", "MM": "Myanmar",
	"NZ": "New Zealand", "LU": "Luxembourg", "BE": "Belgium", "IS": "Iceland",
}

var nameToCountry = map[string]string{
	"germany": "Germany", "usa": "USA", "america": "USA", "united states": "USA",
	"netherlands": "Netherlands", "france": "France", "uk": "UK", "england": "UK",
	"britain": "UK", "canada": "Canada", "japan": "Japan", "singapore": "Singapore",
	"turkey": "Turkey", "turkiye": "Turkey", "finland": "Finland", "sweden": "Sweden",
	"switzerland": "Switzerland", "poland": "Poland", "russia": "Russia",
	"india": "India", "korea": "South Korea", "australia": "Australia",
	"brazil": "Brazil", "italy": "Italy", "spain": "Spain", "austria": "Austria",
	"norway": "Norway", "denmark": "Denmark", "lithuania": "Lithuania",
	"latvia": "Latvia", "estonia": "Estonia", "romania": "Romania",
	"bulgaria": "Bulgaria", "hong kong": "Hong Kong", "taiwan": "Taiwan",
	"thailand": "Thailand", "vietnam": "Vietnam", "malaysia": "Malaysia",
	"indonesia": "Indonesia", "philippines": "Philippines", "south africa": "South Africa",
	"mexico": "Mexico", "argentina": "Argentina", "chile": "Chile",
	"colombia": "Colombia", "peru": "Peru", "ukraine": "Ukraine", "greece": "Greece",
	"portugal": "Portugal", "ireland": "Ireland", "czech": "Czechia",
	"hungary": "Hungary", "croatia": "Croatia", "serbia": "Serbia",
	"israel": "Israel", "saudi": "Saudi Arabia", "qatar": "Qatar",
	"kuwait": "Kuwait", "bahrain": "Bahrain", "oman": "Oman", "jordan": "Jordan",
	"lebanon": "Lebanon", "egypt": "Egypt", "nigeria": "Nigeria", "kenya": "Kenya",
	"morocco": "Morocco", "tunisia": "Tunisia", "albania": "Albania",
	"georgia": "Georgia", "armenia": "Armenia", "azerbaijan": "Azerbaijan",
	"kazakhstan": "Kazakhstan", "uzbekistan": "Uzbekistan", "mongolia": "Mongolia",
	"nepal": "Nepal", "sri lanka": "Sri Lanka", "bangladesh": "Bangladesh",
	"pakistan": "Pakistan", "cambodia": "Cambodia", "laos": "Laos",
	"myanmar": "Myanmar", "new zealand": "New Zealand", "iran": "Iran",
	"uae": "UAE", "emirates": "UAE", "luxembourg": "Luxembourg",
	"belgium": "Belgium", "iceland": "Iceland",
}

func firstNonEmpty(vals ...string) string {
	for _, v := range vals {
		if strings.TrimSpace(v) != "" {
			return v
		}
	}
	return ""
}

func countryFromRemark(remark string) string {
	// Flag emoji: two regional-indicator runes U+1F1E6..U+1F1FF.
	runes := []rune(remark)
	for i := 0; i+1 < len(runes); i++ {
		a, b := runes[i], runes[i+1]
		if a >= 0x1F1E6 && a <= 0x1F1FF && b >= 0x1F1E6 && b <= 0x1F1FF {
			code := string([]rune{'A' + (a - 0x1F1E6), 'A' + (b - 0x1F1E6)})
			if name, ok := flagToCountry[code]; ok {
				return name
			}
		}
	}
	lower := strings.ToLower(remark)
	for name, country := range nameToCountry {
		if strings.Contains(lower, name) {
			return country
		}
	}
	return "Other"
}
