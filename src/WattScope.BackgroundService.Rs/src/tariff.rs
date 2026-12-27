use crate::models::*;
use crate::options::to_wide_null;
use chrono::{NaiveDate, Utc};
use regex::Regex;
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, HashMap};
use std::fs;
use std::path::Path;
use windows_sys::Win32::Networking::WinHttp::{
    WinHttpCloseHandle, WinHttpConnect, WinHttpOpen, WinHttpOpenRequest, WinHttpQueryDataAvailable,
    WinHttpQueryHeaders, WinHttpReadData, WinHttpReceiveResponse, WinHttpSendRequest,
    WinHttpSetTimeouts, WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_FLAG_SECURE,
    WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_QUERY_STATUS_CODE,
};

// ---- Native WinHTTP GET (zero TLS crate overhead, uses Windows SChannel) ----

pub fn winhttp_get(url: &str, bearer_token: Option<&str>, timeout_ms: i32) -> Result<String, String> {
    let (is_https, host, port, path) = parse_url(url)?;
    unsafe {
        let agent = to_wide_null("WattScope/2.2 (Windows NT 10.0; Win64; x64)");
        let session = WinHttpOpen(
            agent.as_ptr(),
            WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
            std::ptr::null(),
            std::ptr::null(),
            0,
        );
        if session.is_null() {
            return Err("WinHttpOpen failed".into());
        }
        WinHttpSetTimeouts(session, timeout_ms, timeout_ms, timeout_ms, timeout_ms);

        let host_w = to_wide_null(&host);
        let connect = WinHttpConnect(session, host_w.as_ptr(), port, 0);
        if connect.is_null() {
            WinHttpCloseHandle(session);
            return Err(format!("WinHttpConnect failed for {host}"));
        }

        let verb_w = to_wide_null("GET");
        let path_w = to_wide_null(&path);
        let flags = if is_https { WINHTTP_FLAG_SECURE } else { 0 };
        let req = WinHttpOpenRequest(
            connect,
            verb_w.as_ptr(),
            path_w.as_ptr(),
            std::ptr::null(),
            std::ptr::null(),
            std::ptr::null(),
            flags,
        );
        if req.is_null() {
            WinHttpCloseHandle(connect);
            WinHttpCloseHandle(session);
            return Err("WinHttpOpenRequest failed".into());
        }

        let headers_str = match bearer_token {
            Some(tok) if !tok.is_empty() => format!("Authorization: Bearer {tok}\r\nAccept: text/html,application/json\r\n"),
            _ => "Accept: text/html,application/json\r\n".to_string(),
        };
        let headers_w = to_wide_null(&headers_str);
        let sent = WinHttpSendRequest(
            req,
            headers_w.as_ptr(),
            (headers_w.len().saturating_sub(1)) as u32,
            std::ptr::null(),
            0,
            0,
            0,
        );
        if sent == 0 || WinHttpReceiveResponse(req, std::ptr::null_mut()) == 0 {
            WinHttpCloseHandle(req);
            WinHttpCloseHandle(connect);
            WinHttpCloseHandle(session);
            return Err(format!("HTTP request failed for {url}"));
        }

        let mut status_code: u32 = 0;
        let mut status_len = std::mem::size_of::<u32>() as u32;
        WinHttpQueryHeaders(
            req,
            WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
            std::ptr::null(),
            &mut status_code as *mut _ as *mut _,
            &mut status_len,
            std::ptr::null_mut(),
        );
        if status_code < 200 || status_code >= 300 {
            WinHttpCloseHandle(req);
            WinHttpCloseHandle(connect);
            WinHttpCloseHandle(session);
            return Err(format!("HTTP {status_code} from {url}"));
        }

        let mut body = Vec::new();
        const MAX_BODY: usize = 2 * 1024 * 1024;
        loop {
            let mut avail: u32 = 0;
            if WinHttpQueryDataAvailable(req, &mut avail) == 0 || avail == 0 {
                break;
            }
            let to_read = (avail as usize).min(65536);
            if body.len() + to_read > MAX_BODY {
                break;
            }
            let start = body.len();
            body.resize(start + to_read, 0);
            let mut read: u32 = 0;
            if WinHttpReadData(req, body[start..].as_mut_ptr() as *mut _, to_read as u32, &mut read) == 0 {
                body.truncate(start);
                break;
            }
            body.truncate(start + read as usize);
            if read == 0 {
                break;
            }
        }

        WinHttpCloseHandle(req);
        WinHttpCloseHandle(connect);
        WinHttpCloseHandle(session);
        Ok(String::from_utf8_lossy(&body).into_owned())
    }
}

fn parse_url(url: &str) -> Result<(bool, String, u16, String), String> {
    let (is_https, rest) = if let Some(r) = url.strip_prefix("https://") {
        (true, r)
    } else if let Some(r) = url.strip_prefix("http://") {
        (false, r)
    } else {
        return Err(format!("Unsupported URL scheme: {url}"));
    };
    let (authority, path) = match rest.find('/') {
        Some(idx) => (&rest[..idx], &rest[idx..]),
        None => (rest, "/"),
    };
    let (host, port) = match authority.rfind(':') {
        Some(idx) => {
            let p = authority[idx + 1..]
                .parse::<u16>()
                .unwrap_or(if is_https { 443 } else { 80 });
            (&authority[..idx], p)
        }
        None => (authority, if is_https { 443 } else { 80 }),
    };
    Ok((is_https, host.to_string(), port, path.to_string()))
}

// ---- Official EVN Tariff Updater & Retail HTML Parser ----

pub fn check_evn_tariffs_live(current: &TariffSchedule) -> TariffUpdateOutcome {
    let now = Utc::now();
    let now_iso = format_utc_rfc3339(now);

    for &url in OFFICIAL_TARIFF_URLS {
        if let Ok(html) = winhttp_get(url, None, 8000) {
            if let Some(parsed) = parse_official_html(&html, url, &now_iso) {
                if parsed.content_sha256 == current.content_sha256 && current.verified_from_official_web {
                    return TariffUpdateOutcome {
                        status: tariff_update_status::ALREADY_UP_TO_DATE,
                        schedule: Some(current.clone()),
                        source_url: url.to_string(),
                        message: format!("Biểu giá EVN đã cập nhật mới nhất từ {url}."),
                        checked_utc: now_iso,
                    };
                }
                return TariffUpdateOutcome {
                    status: tariff_update_status::UPDATED,
                    schedule: Some(parsed),
                    source_url: url.to_string(),
                    message: format!("Đã xác minh biểu giá bán lẻ điện sinh hoạt từ {url}."),
                    checked_utc: now_iso,
                };
            }
        }
    }

    TariffUpdateOutcome {
        status: tariff_update_status::OFFLINE_CACHED_FALLBACK,
        schedule: Some(current.clone()),
        source_url: current.source_url.clone(),
        message: "Không thể xác minh trực tuyến biểu giá mới; giữ nguyên biểu giá hợp lệ gần nhất.".into(),
        checked_utc: now_iso,
    }
}

pub fn parse_official_html(html: &str, source_url: &str, fetched_utc: &str) -> Option<TariffSchedule> {
    if html.trim().is_empty() {
        return None;
    }

    let evnspc_text = extract_evnspc_retail_text(html);
    let mut tiers = if !evnspc_text.is_empty() {
        extract_tiers_from_surface(&evnspc_text)
    } else {
        BTreeMap::new()
    };

    let re_script = Regex::new(r"(?is)<script\b[^>]*>.*?</script>").ok()?;
    let re_style = Regex::new(r"(?is)<style\b[^>]*>.*?</style>").ok()?;
    let re_tag = Regex::new(r"<[^>]+>").ok()?;
    let no_scripts = re_script.replace_all(html, " ");
    let no_styles = re_style.replace_all(&no_scripts, " ");
    let stripped_raw = re_tag.replace_all(&no_styles, " ");
    let stripped = decode_html_entities(&stripped_raw);

    if tiers.len() < 4 {
        let lower = stripped.to_ascii_lowercase();
        let has_retail = lower.contains("bán lẻ") || lower.contains("ban le");
        let has_wholesale = lower.contains("bán buôn") || lower.contains("cho mục đích sinh hoạt");
        if has_wholesale && !has_retail {
            return None;
        }
        tiers = extract_tiers_from_surface(&stripped);
    }

    if tiers.len() < 4 {
        return None;
    }

    let ordered: Vec<TariffTier> = tiers.into_values().collect();
    if !validate_tiers(&ordered) {
        return None;
    }

    let full_text = decode_html_entities(&re_tag.replace_all(html, " "));
    let re_vat = Regex::new(r"(?i)(?:VAT|thu[eế]\s*GTGT)[^\d]{0,20}(\d{1,2}(?:[.,]\d+)?)\s*%").ok()?;
    let vat_rate = re_vat
        .captures(&full_text)
        .and_then(|c| c.get(1))
        .and_then(|m| m.as_str().replace(',', ".").parse::<f64>().ok())
        .map(|v| (v / 100.0).clamp(0.0, 0.25))
        .unwrap_or(0.08);

    let re_date = Regex::new(r"(?i)(?:[aá]p\s*d[uụ]ng\s*t[ừu]|hi[eệ]u\s*l[ựư]c\s*t[ừu]|t[ừu]\s*ng[aà]y)\s*(\d{1,2})/(\d{1,2})/(\d{4})").ok()?;
    let eff_date = re_date
        .captures(&full_text)
        .and_then(|c| {
            let d: u32 = c.get(1)?.as_str().parse().ok()?;
            let m: u32 = c.get(2)?.as_str().parse().ok()?;
            let y: i32 = c.get(3)?.as_str().parse().ok()?;
            NaiveDate::from_ymd_opt(y, m, d)
        })
        .unwrap_or_else(|| NaiveDate::from_ymd_opt(2026, 11, 1).unwrap());
    let eff_utc_ms = vietnam_date_start_utc_ms(eff_date);
    let eff_utc = unix_ms_to_rfc3339(eff_utc_ms);

    let re_dec = Regex::new(r"(?i)(\d{1,5}/Q[ĐD]-BCT)").ok()?;
    let decision_id = re_dec
        .captures(&full_text)
        .and_then(|c| c.get(1))
        .map(|m| m.as_str().to_uppercase());

    let version_id = match &decision_id {
        Some(dec) => format!("EVN-{}-{}", dec.replace('/', "-"), eff_date.format("%Y-%m-%d")),
        None => format!("EVN-WEB-{}", eff_date.format("%Y-%m-%d")),
    };

    let mut canonical = version_id.clone();
    for t in &ordered {
        canonical.push_str(&format!(
            "|{}-{}:{}",
            t.from_kwh_inclusive,
            t.to_kwh_exclusive.map_or_else(|| "+".into(), |v| v.to_string()),
            t.unit_price_ex_vat_vnd
        ));
    }
    canonical.push_str(&format!("|VAT:{vat_rate:.4}"));
    let mut hasher = Sha256::new();
    hasher.update(canonical.as_bytes());
    let sha = format!("{:x}", hasher.finalize());

    let title = match &decision_id {
        Some(dec) if source_url.to_ascii_lowercase().contains("evnspc") => {
            format!("Quyết định {dec} (Đã xác minh EVNSPC)")
        }
        Some(dec) => format!("Quyết định {dec}"),
        None => format!("Biểu giá EVN xác minh từ {source_url}"),
    };

    Some(TariffSchedule {
        version_id,
        source_kind: tariff_source_kind::OFFICIAL_WEB_VERIFIED,
        verified_from_official_web: true,
        effective_from_utc: eff_utc,
        vat_rate,
        tiers: ordered,
        average_reference_rate_vnd: None,
        source_url: source_url.to_string(),
        content_sha256: sha,
        fetched_utc: fetched_utc.to_string(),
        decision_title: title,
    })
}

fn extract_evnspc_retail_text(html: &str) -> String {
    let decoded = decode_html_entities(html);
    let Ok(re_group) = Regex::new(r#"(?is)["']?(?:oldGroup|newGroup)["']?\s*:\s*["']([^"']*sinh\s*ho[ạa]t[^"']*)["']([\s\S]{0,6000}?)["']?rows["']?\s*:\s*\[([\s\S]{10,5000}?)\]"#) else {
        return String::new();
    };
    let Ok(re_row) = Regex::new(r#"(?is)["']?newDesc["']?\s*:\s*["']([^"']+)["'][\s\S]{0,300}?["']?newPrice["']?\s*:\s*["']?(\d{1,2}[.,]\d{3}|\d{4,5})["']?"#) else {
        return String::new();
    };

    for cap in re_group.captures_iter(&decoded) {
        let group = cap.get(1).map(|m| m.as_str()).unwrap_or("");
        let header = cap.get(2).map(|m| m.as_str()).unwrap_or("");
        let combined = format!("{group} {header}").to_lowercase();
        if !combined.contains("bán lẻ") || !combined.contains("sinh hoạt") {
            continue;
        }
        if combined.contains("bán buôn") || combined.contains("mục đích") || combined.contains("trả trước") {
            continue;
        }
        let rows = cap.get(3).map(|m| m.as_str()).unwrap_or("");
        let mut lines = Vec::new();
        for rcap in re_row.captures_iter(rows) {
            let desc = rcap.get(1).map(|m| m.as_str().trim()).unwrap_or("");
            let price = rcap.get(2).map(|m| m.as_str().trim()).unwrap_or("");
            if !desc.is_empty() && !price.is_empty() {
                lines.push(format!("{desc} | {price}"));
            }
        }
        if lines.len() >= 4 {
            return lines.join("\n");
        }
    }
    String::new()
}

fn extract_tiers_from_surface(text: &str) -> BTreeMap<i32, TariffTier> {
    let mut map = BTreeMap::new();
    if let Ok(re_bounded) = Regex::new(
        r"(?i)B[aậ]c\s*([1-6])\b[^\d\n]{0,40}?(?:(?:(\d+)\s*(?:[-–]|đ[eế]n)\s*(\d+))|(?:đ[eế]n\s*(\d+)))[^\d\n]{0,30}?(\d{1,2}[.,]\d{3}|\d{4,5})",
    ) {
        for cap in re_bounded.captures_iter(text) {
            let Some(tnum) = cap.get(1).and_then(|m| m.as_str().parse::<i32>().ok()) else { continue };
            let raw_from = cap.get(2).and_then(|m| m.as_str().parse::<f64>().ok()).unwrap_or(0.0);
            let Some(raw_to) = cap
                .get(3)
                .or_else(|| cap.get(4))
                .and_then(|m| m.as_str().parse::<f64>().ok())
            else {
                continue;
            };
            let Some(price) = cap.get(5).and_then(|m| parse_vnd(m.as_str())) else { continue };
            let norm_from = if tnum == 1 {
                0.0
            } else if (raw_from as i64) % 10 == 1 {
                raw_from - 1.0
            } else {
                raw_from
            };
            map.entry(tnum).or_insert(TariffTier {
                tier_number: tnum,
                from_kwh_inclusive: norm_from,
                to_kwh_exclusive: Some(raw_to),
                unit_price_ex_vat_vnd: price,
            });
        }
    }

    if let Ok(re_open) = Regex::new(
        r"(?i)B[aậ]c\s*([4-6])\b[^\d\n]{0,40}?(?:t[ừu]\s*(\d+)\s*(?:kWh\s*)?tr[ởo]\s*l[eê]n|>\s*(\d+))[^\d\n]{0,30}?(\d{1,2}[.,]\d{3}|\d{4,5})",
    ) {
        for cap in re_open.captures_iter(text) {
            let Some(tnum) = cap.get(1).and_then(|m| m.as_str().parse::<i32>().ok()) else { continue };
            let Some(price) = cap.get(4).and_then(|m| parse_vnd(m.as_str())) else { continue };
            let norm_from = if let Some(f) = cap.get(2).and_then(|m| m.as_str().parse::<f64>().ok()) {
                if (f as i64) % 10 == 1 { f - 1.0 } else { f }
            } else if let Some(g) = cap.get(3).and_then(|m| m.as_str().parse::<f64>().ok()) {
                g
            } else {
                continue;
            };
            map.entry(tnum).or_insert(TariffTier {
                tier_number: tnum,
                from_kwh_inclusive: norm_from,
                to_kwh_exclusive: None,
                unit_price_ex_vat_vnd: price,
            });
        }
    }
    map
}

fn validate_tiers(tiers: &[TariffTier]) -> bool {
    if tiers.len() < 4 || tiers.len() > 8 {
        return false;
    }
    if tiers[0].from_kwh_inclusive != 0.0 {
        return false;
    }
    for i in 0..tiers.len() {
        let t = &tiers[i];
        if t.unit_price_ex_vat_vnd < 500.0 || t.unit_price_ex_vat_vnd > 15_000.0 {
            return false;
        }
        if i + 1 < tiers.len() {
            let Some(hi) = t.to_kwh_exclusive else { return false };
            if (hi - tiers[i + 1].from_kwh_inclusive).abs() > 1.0 {
                return false;
            }
        }
    }
    true
}

fn parse_vnd(s: &str) -> Option<f64> {
    let digits: String = s.chars().filter(|c| c.is_ascii_digit()).collect();
    let v = digits.parse::<f64>().ok()?;
    if (500.0..=15_000.0).contains(&v) {
        Some(v)
    } else {
        None
    }
}

fn decode_html_entities(s: &str) -> String {
    let mut out = s
        .replace("&nbsp;", " ")
        .replace("&amp;", "&")
        .replace("&lt;", "<")
        .replace("&gt;", ">")
        .replace("&quot;", "\"")
        .replace("&#39;", "'");
    if let Ok(re_num) = Regex::new(r"&#(\d+);") {
        out = re_num
            .replace_all(&out, |caps: &regex::Captures| {
                caps.get(1)
                    .and_then(|m| m.as_str().parse::<u32>().ok())
                    .and_then(char::from_u32)
                    .map(|c| c.to_string())
                    .unwrap_or_default()
            })
            .into_owned();
    }
    out
}

// ---- Simple File Secret Store & HTTP Smart Meter Poller ----

pub fn save_secret(path: &Path, key: &str, value: &str) -> Result<(), String> {
    let mut map: HashMap<String, String> = fs::read_to_string(path)
        .ok()
        .and_then(|s| serde_json::from_str(&s).ok())
        .unwrap_or_default();
    map.insert(key.to_string(), value.to_string());
    if let Some(p) = path.parent() {
        let _ = fs::create_dir_all(p);
    }
    let json = serde_json::to_string(&map).map_err(|e| e.to_string())?;
    fs::write(path, json).map_err(|e| e.to_string())
}

pub fn load_secret(path: &Path, key: &str) -> Option<String> {
    let map: HashMap<String, String> = fs::read_to_string(path)
        .ok()
        .and_then(|s| serde_json::from_str(&s).ok())?;
    map.get(key).cloned()
}

pub fn poll_smart_meter(
    cfg: &SmartMeterConfig,
    secrets_path: &Path,
    now_iso: &str,
    ticks: i64,
) -> Option<TelemetrySample> {
    if !cfg.enabled || cfg.endpoint.trim().is_empty() {
        return None;
    }
    let token = load_secret(secrets_path, &cfg.secret_key);
    let url = match cfg.provider_type {
        smart_meter_provider::SHELLY_GEN2 => {
            let base = cfg.endpoint.trim_end_matches('/');
            if base.starts_with("http") {
                format!("{base}/rpc/Switch.GetStatus?id=0")
            } else {
                format!("http://{base}/rpc/Switch.GetStatus?id=0")
            }
        }
        smart_meter_provider::HOME_ASSISTANT => {
            let base = cfg.endpoint.trim_end_matches('/');
            format!("{base}/api/states/{}", cfg.topic_or_entity_id.trim())
        }
        smart_meter_provider::ESP_HOME => {
            let base = cfg.endpoint.trim_end_matches('/');
            format!("{base}/sensor/{}", cfg.topic_or_entity_id.trim())
        }
        _ => return None,
    };

    let body = winhttp_get(&url, token.as_deref(), 2500).ok()?;
    let val: serde_json::Value = serde_json::from_str(&body).ok()?;

    let (watts, energy_wh) = match cfg.provider_type {
        smart_meter_provider::SHELLY_GEN2 => (
            val.get("apower").and_then(|v| v.as_f64()),
            val.get("aenergy").and_then(|a| a.get("total")).and_then(|v| v.as_f64()),
        ),
        smart_meter_provider::HOME_ASSISTANT => (
            val.get("state").and_then(|v| v.as_str()).and_then(|s| s.parse::<f64>().ok()),
            None,
        ),
        smart_meter_provider::ESP_HOME => (val.get("value").and_then(|v| v.as_f64()), None),
        _ => (None, None),
    };

    let mscope = if cfg.plug_scope == smart_meter_scope::PC_AC_ONLY {
        scope::PC_AC
    } else {
        scope::WHOLE_SETUP_AC
    };

    Some(TelemetrySample {
        device_id: "smart-meter:primary".into(),
        component_id: "smart-meter:primary".into(),
        sensor_id: "smart-meter:primary:ac_power".into(),
        sensor_name: format!("Smart Meter ({})", cfg.endpoint),
        provider: "SmartMeter".into(),
        category: category::SMART_METER,
        timestamp_utc: now_iso.to_string(),
        monotonic_ticks: ticks,
        power_watts: watts,
        apparent_power_va: None,
        power_factor: None,
        voltage_volts: val.get("voltage").and_then(|v| v.as_f64()),
        current_amps: val.get("current").and_then(|v| v.as_f64()),
        cumulative_energy_wh: energy_wh,
        measurement_scope: mscope,
        measurement_type: if watts.is_some() {
            measurement_type::EXTERNAL_MEASURED
        } else {
            measurement_type::UNAVAILABLE
        },
        confidence: if watts.is_some() {
            ConfidenceInfo::high(2.0, "External AC Smart Meter measurement")
        } else {
            ConfidenceInfo::none("Smart Meter returned no power field")
        },
        sample_age: "00:00:00".into(),
        status: if watts.is_some() {
            sensor_status::OK
        } else {
            sensor_status::FAULTED
        },
        calibration_version: "external".into(),
        diagnostic_detail: Some(format!("HTTP poll {url}")),
        extra_metrics: None,
    })
}
