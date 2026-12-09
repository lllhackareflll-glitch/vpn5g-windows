package main

import "testing"

func TestValidateEntry(t *testing.T) {
	cases := []struct {
		name string
		e    *ServerEntry
		want ValidationReason
	}{
		{"valid vless tls", &ServerEntry{Protocol: "vless", Host: "example.com", Port: 443, UUID: "550e8400-e29b-41d4-a716-446655440000", Security: "tls", SNI: "example.com", Network: "ws"}, ValidationOK},
		{"valid vless reality", &ServerEntry{Protocol: "vless", Host: "example.com", Port: 443, UUID: "550e8400-e29b-41d4-a716-446655440000", Security: "reality", PBK: "key", SID: "ab12", Network: "tcp"}, ValidationOK},
		{"valid vless pq encryption", &ServerEntry{Protocol: "vless", Host: "example.com", Port: 443, UUID: "550e8400-e29b-41d4-a716-446655440000", Security: "none", Encryption: "mlkem768", Network: "tcp"}, ValidationOK},
		{"unsupported scheme", &ServerEntry{Protocol: "hysteria2", Host: "example.com", Port: 443}, ValidationUnsupportedScheme},
		{"empty host", &ServerEntry{Protocol: "vless", Host: "", Port: 443, UUID: "550e8400-e29b-41d4-a716-446655440000"}, ValidationEmptyHost},
		{"bad port 0", &ServerEntry{Protocol: "vless", Host: "example.com", Port: 0, UUID: "550e8400-e29b-41d4-a716-446655440000"}, ValidationBadPort},
		{"bad port 70000", &ServerEntry{Protocol: "vless", Host: "example.com", Port: 70000, UUID: "550e8400-e29b-41d4-a716-446655440000"}, ValidationBadPort},
		{"bad ipv6", &ServerEntry{Protocol: "vless", Host: "2001:db8:::1", Port: 443, UUID: "550e8400-e29b-41d4-a716-446655440000"}, ValidationBadIPv6},
		{"good ipv6", &ServerEntry{Protocol: "vless", Host: "2001:db8::1", Port: 443, UUID: "550e8400-e29b-41d4-a716-446655440000", Security: "tls", SNI: "example.com"}, ValidationOK},
		{"bad uuid", &ServerEntry{Protocol: "vless", Host: "example.com", Port: 443, UUID: "not-a-uuid"}, ValidationBadUUID},
		{"empty trojan password", &ServerEntry{Protocol: "trojan", Host: "example.com", Port: 443, Password: "", Security: "tls", SNI: "example.com"}, ValidationEmptyPassword},
		{"missing sni", &ServerEntry{Protocol: "vless", Host: "example.com", Port: 443, UUID: "550e8400-e29b-41d4-a716-446655440000", Security: "tls", SNI: ""}, ValidationMissingSNI},
		{"missing reality key", &ServerEntry{Protocol: "vless", Host: "example.com", Port: 443, UUID: "550e8400-e29b-41d4-a716-446655440000", Security: "reality", PBK: "", SID: "ab12"}, ValidationMissingRealityKey},
		{"missing grpc service", &ServerEntry{Protocol: "vless", Host: "example.com", Port: 443, UUID: "550e8400-e29b-41d4-a716-446655440000", Security: "tls", SNI: "example.com", Network: "grpc", ServiceName: ""}, ValidationMissingGRPCService},
		{"insecure tls", &ServerEntry{Protocol: "vless", Host: "example.com", Port: 443, UUID: "550e8400-e29b-41d4-a716-446655440000", Security: "tls", SNI: "example.com", Insecure: true}, ValidationInsecureTLS},
		{"unencrypted vless", &ServerEntry{Protocol: "vless", Host: "example.com", Port: 443, UUID: "550e8400-e29b-41d4-a716-446655440000", Security: "none", Encryption: "none"}, ValidationUnencrypted},
		{"unencrypted vless empty enc", &ServerEntry{Protocol: "vless", Host: "example.com", Port: 443, UUID: "550e8400-e29b-41d4-a716-446655440000", Security: "none"}, ValidationUnencrypted},
		{"vmess scy none no tls", &ServerEntry{Protocol: "vmess", Host: "example.com", Port: 443, UUID: "550e8400-e29b-41d4-a716-446655440000", Security: "none", Method: "none"}, ValidationUnencrypted},
		{"vmess scy none with tls ok", &ServerEntry{Protocol: "vmess", Host: "example.com", Port: 443, UUID: "550e8400-e29b-41d4-a716-446655440000", Security: "tls", SNI: "example.com", Method: "none"}, ValidationOK},
		{"trojan flow", &ServerEntry{Protocol: "trojan", Host: "example.com", Port: 443, Password: "pw", Security: "tls", SNI: "example.com", Flow: "xtls-rprx-vision"}, ValidationTrojanFlow},
		{"trojan no tls", &ServerEntry{Protocol: "trojan", Host: "example.com", Port: 443, Password: "pw", Security: "none"}, ValidationUnencrypted},
		{"weak ss cipher", &ServerEntry{Protocol: "ss", Host: "example.com", Port: 8388, Password: "pw", Method: "aes-128-cfb"}, ValidationWeakSSCipher},
		{"ss none cipher", &ServerEntry{Protocol: "ss", Host: "example.com", Port: 8388, Password: "pw", Method: "none"}, ValidationWeakSSCipher},
		{"good ss cipher", &ServerEntry{Protocol: "ss", Host: "example.com", Port: 8388, Password: "pw", Method: "aes-256-gcm"}, ValidationOK},
		{"good ss 2022 cipher", &ServerEntry{Protocol: "ss", Host: "example.com", Port: 8388, Password: "pw", Method: "2022-blake3-aes-256-gcm"}, ValidationOK},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			if got := validateEntry(tc.e); got != tc.want {
				t.Errorf("validateEntry = %q, want %q", got, tc.want)
			}
		})
	}
}

func TestFlagForCode(t *testing.T) {
	if got := flagForCode("US"); got != "🇺🇸" {
		t.Errorf("flagForCode(US) = %q", got)
	}
	if got := flagForCode("de"); got != "🇩🇪" {
		t.Errorf("flagForCode(de) = %q", got)
	}
	if got := flagForCode(""); got != "🌐" {
		t.Errorf("flagForCode() = %q", got)
	}
	if got := flagForCode("USA"); got != "🌐" {
		t.Errorf("flagForCode(USA) = %q", got)
	}
}

func TestCountryCodeFromRemark(t *testing.T) {
	if got := countryCodeFromRemark("🇩🇪 Germany | @SomeChannel"); got != "DE" {
		t.Errorf("flag remark = %q", got)
	}
	if got := countryCodeFromRemark("سرور آلمان پرسرعت"); got != "DE" {
		t.Errorf("persian remark = %q", got)
	}
	if got := countryCodeFromRemark("NL free server"); got != "NL" {
		t.Errorf("bare token remark = %q", got)
	}
	if got := countryCodeFromRemark("random text without country"); got != "" {
		t.Errorf("unknown remark = %q", got)
	}
}

func TestSanctionPriority(t *testing.T) {
	if sanctionPriority("US") != 0 || sanctionPriority("DE") != 1 || sanctionPriority("CA") != 2 {
		t.Error("US/DE/CA priority wrong")
	}
	if sanctionPriority("FR") != 3 {
		t.Error("FR should be 3")
	}
	if sanctionPriority("IR") != 4 {
		t.Error("IR should be 4")
	}
	if sanctionPriority("") != 5 {
		t.Error("blank should be 5")
	}
}
