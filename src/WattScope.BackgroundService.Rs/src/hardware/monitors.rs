use crate::hardware::inventory::{enum_subkeys, read_reg_binary};
use crate::models::*;
use chrono::{DateTime, Utc};
use std::collections::HashMap;
use std::time::{Duration, Instant};
use windows_sys::Win32::Devices::Display::{
    DestroyPhysicalMonitors, GetMonitorBrightness, GetMonitorCapabilities,
    GetNumberOfPhysicalMonitorsFromHMONITOR, GetPhysicalMonitorsFromHMONITOR,
    GetVCPFeatureAndVCPFeatureReply, PHYSICAL_MONITOR,
};
use windows_sys::Win32::Foundation::{BOOL, LPARAM, RECT};
use windows_sys::Win32::Graphics::Gdi::{EnumDisplayMonitors, HDC, HMONITOR};
use windows_sys::Win32::System::Registry::HKEY_LOCAL_MACHINE;

const MC_CAPS_BRIGHTNESS: u32 = 0x00000002;
const VCP_POWER_MODE: u8 = 0xD6;
const DEFAULT_BRIGHTNESS_PCT: f64 = 70.0;

#[derive(Clone)]
struct EdidMonitor {
    instance_id: String,
    display_name: String,
}

pub struct DdcCiMonitorProvider {
    edid_monitors: Vec<EdidMonitor>,
    cached: Vec<TelemetrySample>,
    last_poll: Option<Instant>,
}

impl DdcCiMonitorProvider {
    pub fn new() -> Self {
        Self {
            edid_monitors: Vec::new(),
            cached: Vec::new(),
            last_poll: None,
        }
    }

    pub fn initialize(&mut self) {
        self.edid_monitors = read_edid_monitors_from_registry();
        self.cached.clear();
        self.last_poll = None;
    }

    pub fn poll(&mut self, now_utc: DateTime<Utc>, ticks: i64) -> Vec<TelemetrySample> {
        let now_iso = format_utc_rfc3339(now_utc);
        if let Some(prev) = self.last_poll {
            if prev.elapsed() < Duration::from_secs(5) && !self.cached.is_empty() {
                return self
                    .cached
                    .iter()
                    .map(|s| {
                        let mut c = s.clone();
                        c.timestamp_utc = now_iso.clone();
                        c.monotonic_ticks = ticks;
                        c
                    })
                    .collect();
            }
        }

        let hmonitors = enum_win32_hmonitors();
        let mut samples = Vec::new();

        if !hmonitors.is_empty() {
            for (idx, hmon) in hmonitors.into_iter().enumerate() {
                let ddc_readings = query_ddc_ci(hmon);
                if !ddc_readings.is_empty() {
                    for (desc, ddc_ok, brightness, power_on) in ddc_readings {
                        let friendly = self
                            .edid_monitors
                            .get(idx)
                            .map(|m| m.display_name.clone())
                            .filter(|s| !s.is_empty())
                            .unwrap_or(desc);
                        let mon_id = format!("monitor:{}:{idx}", sanitize_id(&friendly));
                        samples.push(build_monitor_sample(
                            mon_id,
                            friendly,
                            brightness,
                            ddc_ok,
                            power_on,
                            &now_iso,
                            ticks,
                        ));
                    }
                } else {
                    let friendly = self
                        .edid_monitors
                        .get(idx)
                        .map(|m| m.display_name.clone())
                        .unwrap_or_else(|| format!("Monitor {}", idx + 1));
                    let mon_id = format!("monitor:{}:{idx}", sanitize_id(&friendly));
                    samples.push(build_monitor_sample(
                        mon_id, friendly, None, false, true, &now_iso, ticks,
                    ));
                }
            }
        } else if !self.edid_monitors.is_empty() {
            // Session 0 / Windows Service fallback using Registry EDID (zero WMI!)
            for (idx, em) in self.edid_monitors.iter().enumerate() {
                let mon_id = format!("monitor:{}:{idx}", sanitize_id(&em.instance_id));
                samples.push(build_monitor_sample(
                    mon_id,
                    em.display_name.clone(),
                    None,
                    false,
                    true,
                    &now_iso,
                    ticks,
                ));
            }
        }

        self.cached = samples.clone();
        self.last_poll = Some(Instant::now());
        samples
    }
}

fn build_monitor_sample(
    mon_id: String,
    display_name: String,
    brightness_pct: Option<f64>,
    ddc_supported: bool,
    is_active: bool,
    now_iso: &str,
    ticks: i64,
) -> TelemetrySample {
    let eff_b = brightness_pct.unwrap_or(DEFAULT_BRIGHTNESS_PCT);
    let matched = match_monitor_profile(&display_name);
    let min_w = matched.map(|m| m.min_watts).unwrap_or(12.0);
    let max_w = matched.map(|m| m.max_watts).unwrap_or(32.0);
    let standby_w = matched.map(|m| m.standby_watts).unwrap_or(0.5);
    let profile_matched = matched.is_some();

    let mut extra = HashMap::new();
    extra.insert("brightness_pct".into(), round_n(eff_b, 1));
    extra.insert("brightness_measured".into(), if brightness_pct.is_some() { 1.0 } else { 0.0 });
    extra.insert("ddc_ci_supported".into(), if ddc_supported { 1.0 } else { 0.0 });
    extra.insert("screen_on".into(), if is_active { 1.0 } else { 0.0 });
    extra.insert("display_active".into(), if is_active { 1.0 } else { 0.0 });
    extra.insert("profile_matched".into(), if profile_matched { 1.0 } else { 0.0 });
    extra.insert("p_min_watts".into(), min_w);
    extra.insert("p_max_watts".into(), max_w);
    extra.insert("p_standby_watts".into(), standby_w);

    let method = if ddc_supported && brightness_pct.is_some() {
        format!("DDC/CI brightness={eff_b:.0}%")
    } else {
        format!("Brightness unavailable (assumed {eff_b:.0}%)")
    };
    let range = match matched {
        Some(spec) => format!("matched profile '{}' {min_w:.1}-{max_w:.1} W", spec.display_name),
        None => format!("generic LCD range {min_w:.0}-{max_w:.0} W"),
    };

    TelemetrySample {
        device_id: mon_id.clone(),
        component_id: mon_id.clone(),
        sensor_id: format!("{mon_id}:ac_power"),
        sensor_name: display_name,
        provider: "DdcCiMonitorProvider".into(),
        category: category::MONITOR,
        timestamp_utc: now_iso.to_string(),
        monotonic_ticks: ticks,
        power_watts: None, // Computed by PowerBreakdownEstimator with user overrides
        apparent_power_va: None,
        power_factor: None,
        voltage_volts: None,
        current_amps: None,
        cumulative_energy_wh: None,
        measurement_scope: scope::MONITOR_AC,
        measurement_type: measurement_type::ESTIMATED,
        confidence: ConfidenceInfo::medium(
            if profile_matched && brightness_pct.is_some() {
                15.0
            } else if brightness_pct.is_some() {
                20.0
            } else {
                30.0
            },
            format!("Monitor power model ({method}; {range})"),
        ),
        sample_age: "00:00:00".into(),
        status: if is_active { sensor_status::OK } else { sensor_status::SLEEPING },
        calibration_version: "uncalibrated-v1".into(),
        diagnostic_detail: Some(format!("{method}, Active={is_active}, ProfileMatched={profile_matched}")),
        extra_metrics: Some(extra),
    }
}

unsafe extern "system" fn enum_monitor_cb(
    hmon: HMONITOR,
    _hdc: HDC,
    _rect: *mut RECT,
    lparam: LPARAM,
) -> BOOL {
    let list = &mut *(lparam as *mut Vec<HMONITOR>);
    list.push(hmon);
    1
}

fn enum_win32_hmonitors() -> Vec<HMONITOR> {
    let mut list: Vec<HMONITOR> = Vec::new();
    unsafe {
        EnumDisplayMonitors(
            std::ptr::null_mut(),
            std::ptr::null(),
            Some(enum_monitor_cb),
            &mut list as *mut Vec<HMONITOR> as LPARAM,
        );
    }
    list
}

fn query_ddc_ci(hmon: HMONITOR) -> Vec<(String, bool, Option<f64>, bool)> {
    let mut out = Vec::new();
    unsafe {
        let mut count: u32 = 0;
        if GetNumberOfPhysicalMonitorsFromHMONITOR(hmon, &mut count) == 0 || count == 0 || count > 16 {
            return out;
        }
        let mut phys: Vec<PHYSICAL_MONITOR> = vec![std::mem::zeroed(); count as usize];
        if GetPhysicalMonitorsFromHMONITOR(hmon, count, phys.as_mut_ptr()) == 0 {
            return out;
        }
        for pm in &phys {
            let mut caps: u32 = 0;
            let mut temps: u32 = 0;
            let mut ddc_ok = false;
            let mut brightness = None;
            let mut power_on = true;

            if GetMonitorCapabilities(pm.hPhysicalMonitor, &mut caps, &mut temps) != 0 {
                ddc_ok = (caps & MC_CAPS_BRIGHTNESS) != 0;
            }
            if ddc_ok {
                let (mut min_b, mut cur_b, mut max_b) = (0u32, 0u32, 0u32);
                if GetMonitorBrightness(pm.hPhysicalMonitor, &mut min_b, &mut cur_b, &mut max_b) != 0
                    && max_b > min_b
                {
                    brightness = Some(
                        ((cur_b.saturating_sub(min_b) as f64) * 100.0 / ((max_b - min_b) as f64))
                            .clamp(0.0, 100.0),
                    );
                }
            }
            if caps != 0 {
                let mut cur_val: u32 = 0;
                let mut max_val: u32 = 0;
                if GetVCPFeatureAndVCPFeatureReply(
                    pm.hPhysicalMonitor,
                    VCP_POWER_MODE,
                    std::ptr::null_mut(),
                    &mut cur_val,
                    &mut max_val,
                ) != 0
                    && cur_val > 1
                {
                    power_on = false;
                }
            }

            let desc_buf = pm.szPhysicalMonitorDescription;
            let desc_end = desc_buf
                .iter()
                .position(|&c| c == 0)
                .unwrap_or(desc_buf.len());
            let desc = String::from_utf16_lossy(&desc_buf[..desc_end])
                .trim()
                .to_string();
            out.push((
                if desc.is_empty() { "Generic Monitor".into() } else { desc },
                ddc_ok,
                brightness,
                power_on,
            ));
        }
        DestroyPhysicalMonitors(count, phys.as_mut_ptr());
    }
    out
}

fn read_edid_monitors_from_registry() -> Vec<EdidMonitor> {
    let mut out = Vec::new();
    let base = r"SYSTEM\CurrentControlSet\Enum\DISPLAY";
    for model_key in enum_subkeys(HKEY_LOCAL_MACHINE, base) {
        if model_key.eq_ignore_ascii_case("Default_Monitor") {
            continue;
        }
        let model_path = format!(r"{base}\{model_key}");
        for inst_key in enum_subkeys(HKEY_LOCAL_MACHINE, &model_path) {
            let dp_path = format!(r"{model_path}\{inst_key}\Device Parameters");
            // Prefer only monitors that currently have a Control subkey (active) or valid EDID
            let ctrl_path = format!(r"{model_path}\{inst_key}\Control");
            let is_connected = !enum_subkeys(HKEY_LOCAL_MACHINE, &ctrl_path).is_empty()
                || crate::hardware::inventory::read_reg_sz(HKEY_LOCAL_MACHINE, &ctrl_path, "ActiveService").is_some();

            if let Some(edid) = read_reg_binary(HKEY_LOCAL_MACHINE, &dp_path, "EDID") {
                if edid.len() >= 128 && is_connected {
                    let name = parse_edid_display_name(&edid)
                        .unwrap_or_else(|| model_key.clone());
                    out.push(EdidMonitor {
                        instance_id: format!(r"DISPLAY\{model_key}\{inst_key}"),
                        display_name: name,
                    });
                }
            }
        }
    }
    // If Control check filtered out all (e.g. cold Session 0), take first valid EDID
    if out.is_empty() {
        for model_key in enum_subkeys(HKEY_LOCAL_MACHINE, base) {
            if model_key.eq_ignore_ascii_case("Default_Monitor") {
                continue;
            }
            let model_path = format!(r"{base}\{model_key}");
            for inst_key in enum_subkeys(HKEY_LOCAL_MACHINE, &model_path) {
                let dp_path = format!(r"{model_path}\{inst_key}\Device Parameters");
                if let Some(edid) = read_reg_binary(HKEY_LOCAL_MACHINE, &dp_path, "EDID") {
                    if edid.len() >= 128 {
                        let name = parse_edid_display_name(&edid).unwrap_or_else(|| model_key.clone());
                        out.push(EdidMonitor {
                            instance_id: format!(r"DISPLAY\{model_key}\{inst_key}"),
                            display_name: name,
                        });
                        return out;
                    }
                }
            }
        }
    }
    out
}

fn parse_edid_display_name(edid: &[u8]) -> Option<String> {
    if edid.len() < 128 {
        return None;
    }
    // Manufacturer 3-letter PNP ID in bytes 8..10
    let mfg_raw = u16::from_be_bytes([edid[8], edid[9]]);
    let c1 = (((mfg_raw >> 10) & 0x1F) as u8).saturating_add(b'@') as char;
    let c2 = (((mfg_raw >> 5) & 0x1F) as u8).saturating_add(b'@') as char;
    let c3 = ((mfg_raw & 0x1F) as u8).saturating_add(b'@') as char;
    let mfg = format!("{c1}{c2}{c3}");

    // 4 18-byte descriptor blocks at offsets 54, 72, 90, 108; tag 0xFC = Monitor Name
    let mut model = String::new();
    for off in [54usize, 72, 90, 108] {
        if edid[off] == 0 && edid[off + 1] == 0 && edid[off + 3] == 0xFC {
            let raw = &edid[off + 5..off + 18];
            let s: String = raw
                .iter()
                .take_while(|&&b| b != 0x0A && b != 0x00)
                .map(|&b| b as char)
                .collect();
            model = s.trim().to_string();
            break;
        }
    }

    if model.is_empty() {
        Some(mfg)
    } else if model.to_ascii_uppercase().starts_with(&mfg.to_ascii_uppercase()) {
        Some(model)
    } else {
        Some(format!("{mfg} {model}"))
    }
}

fn sanitize_id(s: &str) -> String {
    s.to_ascii_lowercase()
        .chars()
        .map(|c| if c.is_ascii_alphanumeric() { c } else { '_' })
        .collect::<String>()
        .trim_matches('_')
        .to_string()
}
