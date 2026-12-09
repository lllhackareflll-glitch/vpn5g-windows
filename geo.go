// geo.go — country identity for servers, ported from Android
// Vpn5gGeoIp.kt / Vpn5gCountryGroups.kt (1.1.43).
//
// A server's country comes from its remark first (flag emoji, bare
// 2-letter ISO token, or a Persian/English name contained in it), else
// from the live-list country field. The flag is COMPUTED from the code
// (regional indicators), never a table. The Persian name comes from a
// static table (Android uses Locale; Go has no equivalent here).
// City data does not exist anywhere — it is never invented.

package main

import (
	"strings"
)

// faNameForCode maps ISO code -> Persian country name.
var faNameForCode = map[string]string{
	"US": "آمریکا", "DE": "آلمان", "FR": "فرانسه", "GB": "انگلیس",
	"NL": "هلند", "CA": "کانادا", "TR": "ترکیه", "AE": "امارات",
	"RU": "روسیه", "CN": "چین", "JP": "ژاپن", "KR": "کره",
	"IN": "هند", "BR": "برزیل", "SE": "سوئد", "NO": "نروژ",
	"FI": "فنلاند", "DK": "دانمارک", "CH": "سوئیس", "AT": "اتریش",
	"ES": "اسپانیا", "IT": "ایتالیا", "PL": "لهستان", "UA": "اوکراین",
	"IR": "ایران", "IQ": "عراق", "SA": "عربستان", "QA": "قطر",
	"SG": "سنگاپور", "AU": "استرالیا", "MX": "مکزیک", "AR": "آرژانتین",
	"CL": "شیلی", "CO": "کلمبیا", "PE": "پرو", "EG": "مصر",
	"ID": "اندونزی", "MY": "مالزی", "TH": "تایلند", "VN": "ویتنام",
	"PH": "فیلیپین", "TW": "تایوان", "HK": "هنگ‌کنگ", "GR": "یونان",
	"PT": "پرتغال", "BE": "بلژیک", "IE": "ایرلند", "IS": "ایسلند",
	"HU": "مجارستان", "RO": "رومانی", "BG": "بلغارستان", "HR": "کرواسی",
	"RS": "صربستان", "LU": "لوکزامبورگ", "MT": "مالت", "CY": "قبرس",
	"GE": "گرجستان", "AM": "ارمنستان", "AZ": "آذربایجان", "KZ": "قزاقستان",
	"UZ": "ازبکستان", "PK": "پاکستان", "BD": "بنگلادش", "NP": "نپال",
	"NZ": "نیوزیلند", "CZ": "چک", "LT": "لیتوانی", "LV": "لتونی",
	"EE": "استونی", "ZA": "آفریقای جنوبی", "NG": "نیجریه", "KE": "کنیا",
	"KW": "کویت", "BH": "بحرین", "OM": "عمان", "JO": "اردن",
	"LB": "لبنان", "MA": "مراکش", "TN": "تونس", "AL": "آلبانی",
	"MK": "مقدونیه", "BA": "بوسنی", "MN": "مغولستان", "LK": "سریلانکا",
	"KH": "کامبوج", "LA": "لائوس", "MM": "میانمار",
}

// faNameToCode is the reverse lookup used when a remark contains a
// Persian country name (Android Vpn5gGeoIp.FA_NAME_TO_CODE).
var faNameToCode = map[string]string{}

func init() {
	for code, fa := range faNameForCode {
		faNameToCode[fa] = code
	}
	// Aliases Android lists separately.
	faNameToCode["ایالات متحده"] = "US"
	faNameToCode["انگلستان"] = "GB"
	faNameToCode["بریتانیا"] = "GB"
	faNameToCode["هنگ کنگ"] = "HK"
}

// flagForCode computes the flag emoji from a 2-letter ISO code
// (regional-indicator pair). Anything else renders as 🌐.
func flagForCode(code string) string {
	code = strings.ToUpper(strings.TrimSpace(code))
	if len(code) != 2 {
		return "🌐"
	}
	a, b := code[0], code[1]
	if a < 'A' || a > 'Z' || b < 'A' || b > 'Z' {
		return "🌐"
	}
	return string([]rune{0x1F1E6 + rune(a-'A'), 0x1F1E6 + rune(b-'A')})
}

// countryCodeFromRemark resolves an ISO country code from a config
// remark: (a) leading flag emoji, (b) bare 2-letter ISO token,
// (c) Persian name contained in the remark. Empty when unknown.
func countryCodeFromRemark(remark string) string {
	runes := []rune(remark)
	for i := 0; i+1 < len(runes); i++ {
		a, b := runes[i], runes[i+1]
		if a >= 0x1F1E6 && a <= 0x1F1FF && b >= 0x1F1E6 && b <= 0x1F1FF {
			code := string([]rune{'A' + (a - 0x1F1E6), 'A' + (b - 0x1F1E6)})
			if _, ok := faNameForCode[code]; ok {
				return code
			}
			if _, ok := flagToCountry[code]; ok {
				return code
			}
		}
	}
	// Bare 2-letter token bounded by non-letters.
	upper := strings.ToUpper(remark)
	for i := 0; i+1 < len(upper); i++ {
		a, b := upper[i], upper[i+1]
		if a >= 'A' && a <= 'Z' && b >= 'A' && b <= 'Z' {
			beforeOK := i == 0 || !(upper[i-1] >= 'A' && upper[i-1] <= 'Z')
			afterOK := i+2 >= len(upper) || !(upper[i+2] >= 'A' && upper[i+2] <= 'Z')
			if beforeOK && afterOK {
				code := upper[i : i+2]
				if _, ok := faNameForCode[code]; ok {
					return code
				}
				if _, ok := flagToCountry[code]; ok {
					return code
				}
			}
		}
	}
	for fa, code := range faNameToCode {
		if strings.Contains(remark, fa) {
			return code
		}
	}
	lower := strings.ToLower(remark)
	for name, country := range nameToCountry {
		if strings.Contains(lower, name) {
			// Map the English name back to a code via flagToCountry.
			for code, en := range flagToCountry {
				if strings.EqualFold(en, country) {
					return code
				}
			}
		}
	}
	return ""
}

// sanctionBypassCodes is Android's SANCTION_BYPASS_CODES (44 codes):
// countries whose servers can bypass sanctioned apps.
var sanctionBypassCodes = map[string]bool{
	"US": true, "CA": true, "GB": true, "DE": true, "FR": true,
	"NL": true, "FI": true, "SE": true, "NO": true, "DK": true,
	"CH": true, "AT": true, "BE": true, "IE": true, "IT": true,
	"ES": true, "PT": true, "PL": true, "CZ": true, "SK": true,
	"HU": true, "RO": true, "BG": true, "GR": true, "JP": true,
	"KR": true, "SG": true, "AU": true, "NZ": true, "IL": true,
	"AE": true, "TR": true, "IN": true, "BR": true, "MX": true,
	"AR": true, "CL": true, "ZA": true, "MY": true, "TH": true,
	"VN": true, "ID": true, "PH": true, "TW": true, "HK": true,
}

// sanctionPriority is Android's priorityOf: US -> 0, DE -> 1, CA -> 2,
// other bypass codes -> 3, other known codes -> 4, blank/unknown -> 5.
func sanctionPriority(code string) int {
	switch strings.ToUpper(strings.TrimSpace(code)) {
	case "US":
		return 0
	case "DE":
		return 1
	case "CA":
		return 2
	}
	if sanctionBypassCodes[strings.ToUpper(strings.TrimSpace(code))] {
		return 3
	}
	if _, ok := faNameForCode[strings.ToUpper(strings.TrimSpace(code))]; ok {
		return 4
	}
	if _, ok := flagToCountry[strings.ToUpper(strings.TrimSpace(code))]; ok {
		return 4
	}
	return 5
}

// codeForCountryName resolves an ISO code from a country name (Android
// Vpn5gGeoIp.codeForCountryName, v1.1.42): a bare 2-letter ISO code
// passes through; else exact then contained match in the Persian map;
// else an English name via flagToCountry.
func codeForCountryName(name string) string {
	name = strings.TrimSpace(name)
	if len(name) == 2 {
		if code := strings.ToUpper(name); faNameForCode[code] != "" || flagToCountry[code] != "" {
			return code
		}
	}
	if code, ok := faNameToCode[name]; ok {
		return code
	}
	for fa, code := range faNameToCode {
		if strings.Contains(name, fa) {
			return code
		}
	}
	for code, en := range flagToCountry {
		if strings.EqualFold(en, name) {
			return code
		}
	}
	lower := strings.ToLower(name)
	for n, country := range nameToCountry {
		if strings.Contains(lower, n) {
			for code, en := range flagToCountry {
				if strings.EqualFold(en, country) {
					return code
				}
			}
		}
	}
	return ""
}
