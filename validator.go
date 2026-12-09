// validator.go — port of Android Vpn5gServerValidator.kt (1.1.43).
//
// The Windows engine used to accept every link parseLink could read and
// hand it to the core, so the fastest-picked servers were often configs
// the core refuses outright (allowInsecure, unencrypted VLESS, weak SS
// ciphers, Trojan flow). sing-box, like xray-core >= 26.2.6 / >= 26.7.11,
// rejects those at config load — the whole connect chain then failed
// with a generic error. Validation runs at sync time (invalid configs
// are dropped silently, only the count is logged — never the URI) and
// again at connect time (an invalid candidate is skipped).
//
// Check order matches Android exactly; the first failure wins.

package main

import (
	"net/netip"
	"regexp"
	"strings"
)

// ValidationReason is one of Android's Reason enum values.
type ValidationReason string

const (
	ValidationOK                 ValidationReason = "ok"
	ValidationUnsupportedScheme  ValidationReason = "unsupported_scheme"
	ValidationEmptyHost          ValidationReason = "empty_host"
	ValidationBadPort            ValidationReason = "bad_port"
	ValidationBadIPv6            ValidationReason = "bad_ipv6"
	ValidationBadUUID            ValidationReason = "bad_uuid"
	ValidationEmptyPassword      ValidationReason = "empty_password"
	ValidationMissingSNI         ValidationReason = "missing_sni"
	ValidationMissingRealityKey  ValidationReason = "missing_reality_key"
	ValidationMissingGRPCService ValidationReason = "missing_grpc_service"
	ValidationInsecureTLS        ValidationReason = "insecure_tls"
	ValidationUnencrypted        ValidationReason = "unencrypted"
	ValidationWeakSSCipher       ValidationReason = "weak_ss_cipher"
	ValidationTrojanFlow         ValidationReason = "trojan_flow"
)

var uuidRe = regexp.MustCompile(`^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$`)

// aeadSSCiphers is the AEAD set from Android (case-insensitive).
// Stream ciphers (aes-*-cfb, rc4-md5), "none" and "plain" are rejected.
var aeadSSCiphers = map[string]bool{
	"aes-128-gcm":                   true,
	"aes-256-gcm":                   true,
	"chacha20-poly1305":             true,
	"chacha20-ietf-poly1305":        true,
	"xchacha20-poly1305":            true,
	"2022-blake3-aes-128-gcm":       true,
	"2022-blake3-aes-256-gcm":       true,
	"2022-blake3-chacha20-poly1305": true,
}

func isValidUUID(s string) bool { return uuidRe.MatchString(strings.TrimSpace(s)) }

// validateEntry checks a parsed ServerEntry. The entry must carry the
// validation fields parseLink fills in (UUID/Password/Method/Security/
// SNI/PBK/SID/Network/ServiceName/Insecure/Encryption/Flow).
func validateEntry(e *ServerEntry) ValidationReason {
	if e == nil {
		return ValidationUnsupportedScheme
	}
	switch strings.ToLower(e.Protocol) {
	case "vless", "vmess", "trojan", "ss":
	default:
		return ValidationUnsupportedScheme
	}
	host := strings.TrimSpace(e.Host)
	if host == "" {
		return ValidationEmptyHost
	}
	if e.Port < 1 || e.Port > 65535 {
		return ValidationBadPort
	}
	if strings.Contains(host, ":") {
		// IPv6 literal (brackets already stripped by parseLink).
		if _, err := netip.ParseAddr(host); err != nil {
			return ValidationBadIPv6
		}
	}
	sec := strings.ToLower(strings.TrimSpace(e.Security))
	switch strings.ToLower(e.Protocol) {
	case "vless", "vmess":
		if !isValidUUID(e.UUID) {
			return ValidationBadUUID
		}
	case "trojan", "ss":
		if strings.TrimSpace(e.Password) == "" {
			return ValidationEmptyPassword
		}
	}
	if sec == "tls" && strings.TrimSpace(e.SNI) == "" {
		return ValidationMissingSNI
	}
	if sec == "reality" {
		if strings.TrimSpace(e.PBK) == "" || strings.TrimSpace(e.SID) == "" {
			return ValidationMissingRealityKey
		}
	}
	if strings.ToLower(strings.TrimSpace(e.Network)) == "grpc" && strings.TrimSpace(e.ServiceName) == "" {
		return ValidationMissingGRPCService
	}
	// Encrypted-only filter (Android v1.1.7): runs after structural checks.
	// The app never pins a CA, so any allowInsecure link is rejected.
	if e.Insecure {
		return ValidationInsecureTLS
	}
	switch strings.ToLower(e.Protocol) {
	case "vless":
		if sec != "tls" && sec != "reality" {
			enc := strings.ToLower(strings.TrimSpace(e.Encryption))
			if enc == "" || enc == "none" {
				return ValidationUnencrypted
			}
		}
	case "vmess":
		if strings.ToLower(strings.TrimSpace(e.Method)) == "none" && sec != "tls" && sec != "reality" {
			return ValidationUnencrypted
		}
	case "trojan":
		if strings.TrimSpace(e.Flow) != "" {
			return ValidationTrojanFlow
		}
		if sec != "tls" && sec != "reality" {
			return ValidationUnencrypted
		}
	case "ss":
		if !aeadSSCiphers[strings.ToLower(strings.TrimSpace(e.Method))] {
			return ValidationWeakSSCipher
		}
	}
	return ValidationOK
}
