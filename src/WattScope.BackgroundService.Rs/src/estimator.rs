use crate::models::*;
use chrono::{DateTime, Utc};
use std::collections::{HashSet, VecDeque};
use uuid::Uuid;

// ---- PSU Efficiency Model ----

const UNCERTIFIED_CURVE: &[(f64, f64)] = &[
    (0.01, 0.52), (0.05, 0.62), (0.10, 0.68), (0.20, 0.72), (0.50, 0.75), (1.00, 0.72), (1.20, 0.70),
];
const STANDARD_CURVE: &[(f64, f64)] = &[
    (0.01, 0.58), (0.05, 0.68), (0.10, 0.74), (0.20, 0.80), (0.50, 0.80), (1.00, 0.80), (1.20, 0.78),
];
const BRONZE_CURVE: &[(f64, f64)] = &[
    (0.01, 0.62), (0.05, 0.72), (0.10, 0.78), (0.20, 0.82), (0.50, 0.85), (1.00, 0.82), (1.20, 0.80),
];
const SILVER_CURVE: &[(f64, f64)] = &[
    (0.01, 0.65), (0.05, 0.75), (0.10, 0.81), (0.20, 0.85), (0.50, 0.88), (1.00, 0.85), (1.20, 0.83),
];
const GOLD_CURVE: &[(f64, f64)] = &[
    (0.01, 0.68), (0.05, 0.78), (0.10, 0.84), (0.20, 0.87), (0.50, 0.90), (1.00, 0.87), (1.20, 0.85),
];
const PLATINUM_CURVE: &[(f64, f64)] = &[
    (0.01, 0.70), (0.05, 0.80), (0.10, 0.86), (0.20, 0.90), (0.50, 0.92), (1.00, 0.89), (1.20, 0.87),
];
const TITANIUM_CURVE: &[(f64, f64)] = &[
    (0.01, 0.74), (0.05, 0.84), (0.10, 0.90), (0.20, 0.92), (0.50, 0.94), (1.00, 0.90), (1.20, 0.88),
];

pub fn evaluate_psu(
    p_dc_watts: f64,
    psu: &PsuConfig,
    calibration: Option<&CalibrationProfile>,
) -> (f64, f64) {
    let rated = if psu.rated_watts.is_finite() && psu.rated_watts > 10.0 {
        psu.rated_watts
    } else {
        450.0
    };
    let safe_dc = if p_dc_watts.is_finite() && p_dc_watts > 0.0 {
        p_dc_watts
    } else {
        0.0
    };
    let load_fraction = (safe_dc / rated).clamp(0.01, 1.20);

    let custom_owned: Vec<(f64, f64)> = if let Some(cal) = calibration {
        if cal.calibrated_psu_curve.len() >= 2 && psu.efficiency_tier == psu_tier::CALIBRATED {
            normalize_curve(&cal.calibrated_psu_curve)
        } else if let Some(ref custom) = psu.custom_curve_points {
            if custom.len() >= 2 {
                normalize_curve(custom)
            } else {
                normalize_curve(&cal.calibrated_psu_curve)
            }
        } else if cal.calibrated_psu_curve.len() >= 2 {
            normalize_curve(&cal.calibrated_psu_curve)
        } else {
            Vec::new()
        }
    } else if let Some(ref custom) = psu.custom_curve_points {
        if custom.len() >= 2 {
            normalize_curve(custom)
        } else {
            Vec::new()
        }
    } else {
        Vec::new()
    };

    let curve: &[(f64, f64)] = if custom_owned.len() >= 2 {
        &custom_owned
    } else {
        match psu.efficiency_tier {
            psu_tier::UNCERTIFIED => UNCERTIFIED_CURVE,
            psu_tier::STANDARD_80PLUS => STANDARD_CURVE,
            psu_tier::BRONZE_80PLUS => BRONZE_CURVE,
            psu_tier::SILVER_80PLUS => SILVER_CURVE,
            psu_tier::GOLD_80PLUS => GOLD_CURVE,
            psu_tier::PLATINUM_80PLUS => PLATINUM_CURVE,
            psu_tier::TITANIUM_80PLUS => TITANIUM_CURVE,
            _ => BRONZE_CURVE,
        }
    };

    let eff = interpolate_curve(curve, load_fraction).clamp(0.30, 0.99);
    (load_fraction, eff)
}

fn normalize_curve(pts: &[PsuCurvePoint]) -> Vec<(f64, f64)> {
    let mut v: Vec<(f64, f64)> = pts
        .iter()
        .filter(|p| {
            p.load_fraction.is_finite()
                && p.efficiency.is_finite()
                && p.load_fraction > 0.0
                && p.efficiency > 0.20
                && p.efficiency <= 0.99
        })
        .map(|p| (p.load_fraction, p.efficiency))
        .collect();
    v.sort_by(|a, b| a.0.partial_cmp(&b.0).unwrap_or(std::cmp::Ordering::Equal));
    v
}

fn interpolate_curve(curve: &[(f64, f64)], load: f64) -> f64 {
    if curve.is_empty() {
        return 0.80;
    }
    if load <= curve[0].0 {
        return curve[0].1;
    }
    if load >= curve[curve.len() - 1].0 {
        return curve[curve.len() - 1].1;
    }
    for w in curve.windows(2) {
        let (x0, y0) = w[0];
        let (x1, y1) = w[1];
        if load >= x0 && load <= x1 {
            let span = x1 - x0;
            if span <= 1e-9 {
                return y0;
            }
            return y0 + ((load - x0) / span) * (y1 - y0);
        }
    }
    curve[curve.len() - 1].1
}

// ---- Component Estimation & Overlap-Safe Power Breakdown ----

fn has_usable_watts(s: &TelemetrySample) -> bool {
    matches!(s.power_watts, Some(w) if w.is_finite() && w >= 0.0)
        && s.measurement_type != measurement_type::UNAVAILABLE
        && (s.status == sensor_status::OK || s.status == sensor_status::SLEEPING)
}

fn is_internal_dc_category(cat: i32) -> bool {
    matches!(
        cat,
        category::CPU_PACKAGE
            | category::CPU_CORE
            | category::CPU_UNCORE
            | category::CPU_IGPU
            | category::CPU_DRAM
            | category::RAM
            | category::GPU_BOARD
            | category::GPU_CORE
            | category::GPU_VRAM
            | category::MOTHERBOARD
            | category::VRM
            | category::PCIE_DEVICE
            | category::STORAGE_NVME
            | category::STORAGE_SATA_SSD
            | category::STORAGE_HDD
            | category::STORAGE_EXTERNAL
            | category::COOLING_FAN
            | category::COOLING_PUMP
            | category::PERIPHERAL_INTERNAL
    )
}

fn find_matching_monitor_config<'a>(
    sample: &TelemetrySample,
    config: &'a PowerModelConfig,
    detected_count: usize,
) -> Option<&'a MonitorConfig> {
    if config.monitors.is_empty() {
        return None;
    }
    if let Some(m) = config.monitors.iter().find(|m| {
        m.monitor_id.eq_ignore_ascii_case(&sample.device_id)
            || m.monitor_id.eq_ignore_ascii_case(&sample.component_id)
    }) {
        return Some(m);
    }
    let sn_lower = sample.sensor_name.to_ascii_lowercase();
    if let Some(m) = config.monitors.iter().find(|m| {
        !m.name.trim().is_empty() && {
            let mn = m.name.to_ascii_lowercase();
            sn_lower.contains(&mn) || mn.contains(&sn_lower)
        }
    }) {
        return Some(m);
    }
    if config.monitors.len() == 1 && detected_count <= 1 {
        return Some(&config.monitors[0]);
    }
    None
}

fn estimate_monitor_sample(
    sample: &TelemetrySample,
    config: &PowerModelConfig,
    detected_count: usize,
) -> TelemetrySample {
    let matched = find_matching_monitor_config(sample, config, detected_count);
    let catalog = if matched.is_none() {
        Some(match_monitor_profile(&sample.sensor_name).unwrap_or(GENERIC_MONITOR_SPEC))
    } else {
        None
    };

    let p_min = matched
        .map(|m| m.min_watts)
        .or_else(|| catalog.map(|c| c.min_watts))
        .unwrap_or(12.0);
    let p_max = matched
        .map(|m| m.max_watts)
        .or_else(|| catalog.map(|c| c.max_watts))
        .unwrap_or(32.0);
    let standby = matched
        .map(|m| m.standby_watts)
        .or_else(|| catalog.map(|c| c.standby_watts))
        .unwrap_or(0.5);
    let calibrated = matched.map(|m| m.is_user_calibrated).unwrap_or(false);

    let screen_on = sample
        .extra_metrics
        .as_ref()
        .and_then(|m| m.get("screen_on").or_else(|| m.get("display_active")))
        .map(|v| *v >= 0.5)
        .unwrap_or(sample.status != sensor_status::SLEEPING);

    let mut out = sample.clone();
    if !screen_on {
        out.power_watts = Some(round_n(standby, 2));
        out.measurement_type = if calibrated {
            measurement_type::USER_CONFIGURED
        } else {
            measurement_type::ESTIMATED
        };
        out.status = sensor_status::SLEEPING;
        out.confidence = ConfidenceInfo::medium(
            if calibrated { 10.0 } else { 20.0 },
            format!("Monitor display off standby ({standby:.1}W)"),
        );
        return out;
    }

    let brightness = sample
        .extra_metrics
        .as_ref()
        .and_then(|m| m.get("brightness_pct"))
        .copied()
        .unwrap_or(70.0)
        .clamp(0.0, 100.0);

    let p_mon = p_min + (brightness / 100.0).powf(1.2) * (p_max - p_min).max(0.0);
    out.power_watts = Some(round_n(p_mon, 2));
    out.measurement_type = if calibrated {
        measurement_type::USER_CONFIGURED
    } else {
        measurement_type::ESTIMATED
    };
    out.status = sensor_status::OK;
    out.confidence = if calibrated {
        ConfidenceInfo::high(
            10.0,
            format!("User-calibrated monitor curve [{p_min:.1}W..{p_max:.1}W] at {brightness:.0}% brightness"),
        )
    } else {
        ConfidenceInfo::medium(
            20.0,
            format!("DDC/CI monitor curve [{p_min:.1}W..{p_max:.1}W] at {brightness:.0}% brightness, ±20%"),
        )
    };
    out
}

fn estimate_motherboard_sample(
    sample: &TelemetrySample,
    config: &PowerModelConfig,
    cpu_and_ram_dc: f64,
) -> TelemetrySample {
    let is_mobile = config.is_mobile_form_factor
        || sample
            .extra_metrics
            .as_ref()
            .and_then(|m| m.get("is_mobile"))
            .map(|v| *v >= 0.5)
            .unwrap_or(false);

    let p_chipset_idle = if is_mobile { 4.0 } else { 12.0 };
    let k_vrm = 0.08;
    let non_gpu_pcie = if config.non_gpu_pcie_count > 0 {
        config.non_gpu_pcie_count
    } else {
        sample
            .extra_metrics
            .as_ref()
            .and_then(|m| m.get("active_pcie_non_gpu").or_else(|| m.get("pcie_non_gpu_count")))
            .map(|v| v.round().clamp(0.0, 16.0) as i32)
            .unwrap_or(0)
    };

    let p_pcie = 2.0 * (non_gpu_pcie.max(0) as f64);
    let p_mb = p_chipset_idle + k_vrm * cpu_and_ram_dc.max(0.0) + p_pcie;

    let mut out = sample.clone();
    let mut metrics = out.extra_metrics.take().unwrap_or_default();
    metrics.insert("vrm_loss_applied".to_string(), 1.0);
    out.power_watts = Some(round_n(p_mb, 2));
    out.measurement_type = measurement_type::ESTIMATED;
    out.status = sensor_status::OK;
    out.confidence = ConfidenceInfo::low(
        30.0,
        format!(
            "Motherboard/VRM model: chipset_idle={p_chipset_idle:.1}W + 8%*(CPU+RAM={cpu_and_ram_dc:.1}W) + PCIe={p_pcie:.1}W, ±30% error margin"
        ),
    );
    out.extra_metrics = Some(metrics);
    out
}

pub fn compute_power_breakdown(
    raw_samples: &[TelemetrySample],
    config: &PowerModelConfig,
    calibration: Option<&CalibrationProfile>,
    now_utc: DateTime<Utc>,
    monotonic_ticks: i64,
) -> PowerBreakdown {
    let mut dedup_notes: Vec<String> = Vec::new();
    let mut excluded_ids: Vec<String> = Vec::new();
    let mut processed: Vec<TelemetrySample> = Vec::with_capacity(raw_samples.len() + 4);

    // 1. Sanitize & resolve SmartMeter VA/PF
    for s in raw_samples {
        let mut item = s.clone();
        if let Some(w) = item.power_watts {
            if !w.is_finite() || w < 0.0 || w > 50_000.0 {
                item.power_watts = None;
                item.measurement_type = measurement_type::UNAVAILABLE;
                item.status = sensor_status::FAULTED;
            }
        } else if item.category == category::SMART_METER || item.category == category::UPS {
            if let Some(va) = item.apparent_power_va.filter(|v| v.is_finite() && *v > 0.0) {
                let pf = item
                    .power_factor
                    .filter(|v| v.is_finite() && *v > 0.0 && *v <= 1.0)
                    .or_else(|| {
                        if config.allow_assumed_power_factor {
                            Some(config.assumed_power_factor.clamp(0.5, 1.0))
                        } else {
                            None
                        }
                    });
                if let Some(pf_val) = pf {
                    item.power_watts = Some(round_n(va * pf_val, 2));
                    item.measurement_type = measurement_type::ESTIMATED;
                    item.status = sensor_status::OK;
                    dedup_notes.push(format!(
                        "Resolved SmartMeter VA ({va:.1} VA) * PF ({pf_val:.2}) = {:.1} W",
                        va * pf_val
                    ));
                }
            }
        }
        processed.push(item);
    }

    let detected_monitor_count = processed
        .iter()
        .filter(|s| s.category == category::MONITOR)
        .count();

    // 2. Estimate monitors and sleeping storage drives where needed
    for item in &mut processed {
        if item.category == category::MONITOR
            && (item.status == sensor_status::OK || item.status == sensor_status::SLEEPING)
            && (item.power_watts.is_none() || item.measurement_type == measurement_type::ESTIMATED)
        {
            *item = estimate_monitor_sample(item, config, detected_monitor_count);
        } else if item.category == category::STORAGE_HDD
            && item.status == sensor_status::SLEEPING
            && item.power_watts.is_none()
        {
            let is_25 = item
                .extra_metrics
                .as_ref()
                .and_then(|m| m.get("form_factor"))
                .map(|v| (*v - 2.5).abs() < 0.2)
                .unwrap_or(false);
            item.power_watts = Some(if is_25 { 0.2 } else { 0.3 });
            item.measurement_type = measurement_type::ESTIMATED;
        }
    }

    // 3. CPU Package deduplication (CpuPackage supersedes CpuCore / CpuUncore / CpuIGpu)
    let has_cpu_pkg = processed
        .iter()
        .any(|s| s.category == category::CPU_PACKAGE && has_usable_watts(s));

    let mut cpu_dc = 0.0;
    let mut ram_dc = 0.0;
    let mut has_hw_dram = false;

    for s in &processed {
        if s.category == category::CPU_PACKAGE && has_usable_watts(s) {
            cpu_dc += s.power_watts.unwrap_or(0.0);
        } else if matches!(
            s.category,
            category::CPU_CORE | category::CPU_UNCORE | category::CPU_IGPU
        ) {
            if has_cpu_pkg {
                excluded_ids.push(s.sensor_id.clone());
                dedup_notes.push(format!(
                    "Excluded sub-domain '{}' because active CpuPackage already encompasses this power domain.",
                    s.sensor_id
                ));
            } else if has_usable_watts(s) {
                cpu_dc += s.power_watts.unwrap_or(0.0);
            }
        } else if s.category == category::CPU_DRAM && has_usable_watts(s) {
            has_hw_dram = true;
            ram_dc += s.power_watts.unwrap_or(0.0);
        }
    }

    for s in &processed {
        if s.category == category::RAM {
            if has_hw_dram {
                excluded_ids.push(s.sensor_id.clone());
                dedup_notes.push(format!(
                    "Excluded estimated Ram '{}' because separate CpuDram telemetry is active.",
                    s.sensor_id
                ));
            } else if has_usable_watts(s) {
                ram_dc += s.power_watts.unwrap_or(0.0);
            }
        }
    }

    // 4. Motherboard / VRM estimation with k_vrm * (P_cpu + P_ram)
    let cpu_and_ram_dc = cpu_dc + ram_dc;
    for item in &mut processed {
        if matches!(item.category, category::MOTHERBOARD | category::VRM) {
            let vrm_applied = item
                .extra_metrics
                .as_ref()
                .and_then(|m| m.get("vrm_loss_applied"))
                .map(|v| *v >= 0.5)
                .unwrap_or(false);
            if !has_usable_watts(item) || !vrm_applied {
                *item = estimate_motherboard_sample(item, config, cpu_and_ram_dc);
            }
        }
    }

    // 5. Append user-configured AIO pump, non-DDC monitors, external devices
    let now_iso = format_utc_rfc3339(now_utc);
    if config.configured_aio_pump_watts > 0.0
        && !processed
            .iter()
            .any(|s| s.category == category::COOLING_PUMP && has_usable_watts(s))
    {
        processed.push(TelemetrySample {
            device_id: "config-cooling-pump".into(),
            component_id: "aio-pump".into(),
            sensor_id: "config:aio-pump".into(),
            sensor_name: "Configured AIO Pump".into(),
            provider: "UserConfig".into(),
            category: category::COOLING_PUMP,
            timestamp_utc: now_iso.clone(),
            monotonic_ticks,
            power_watts: Some(round_n(config.configured_aio_pump_watts, 2)),
            apparent_power_va: None,
            power_factor: None,
            voltage_volts: None,
            current_amps: None,
            cumulative_energy_wh: None,
            measurement_scope: scope::COMPONENT,
            measurement_type: measurement_type::USER_CONFIGURED,
            confidence: ConfidenceInfo::medium(20.0, "User-configured AIO pump power"),
            sample_age: "00:00:00".into(),
            status: sensor_status::OK,
            calibration_version: config.calibration_version.clone(),
            diagnostic_detail: None,
            extra_metrics: None,
        });
    }

    for mon in &config.monitors {
        let already = processed.iter().any(|s| {
            s.category == category::MONITOR
                && find_matching_monitor_config(s, config, detected_monitor_count)
                    .map(|m| m.monitor_id.eq_ignore_ascii_case(&mon.monitor_id))
                    .unwrap_or(false)
        });
        if !already && !mon.use_ddc_ci {
            let est = mon.min_watts + 0.70f64.powf(1.2) * (mon.max_watts - mon.min_watts).max(0.0);
            processed.push(TelemetrySample {
                device_id: mon.monitor_id.clone(),
                component_id: mon.monitor_id.clone(),
                sensor_id: format!("config:monitor:{}", mon.monitor_id),
                sensor_name: mon.name.clone(),
                provider: "UserConfig".into(),
                category: category::MONITOR,
                timestamp_utc: now_iso.clone(),
                monotonic_ticks,
                power_watts: Some(round_n(est, 2)),
                apparent_power_va: None,
                power_factor: None,
                voltage_volts: None,
                current_amps: None,
                cumulative_energy_wh: None,
                measurement_scope: scope::MONITOR_AC,
                measurement_type: measurement_type::USER_CONFIGURED,
                confidence: ConfidenceInfo::medium(
                    if mon.is_user_calibrated { 10.0 } else { 25.0 },
                    "Configured monitor profile (DDC/CI disabled, assumed 70% brightness)",
                ),
                sample_age: "00:00:00".into(),
                status: sensor_status::OK,
                calibration_version: config.calibration_version.clone(),
                diagnostic_detail: None,
                extra_metrics: None,
            });
        }
    }

    for ext in config
        .external_devices
        .iter()
        .filter(|d| d.enabled && d.watts.is_finite() && d.watts > 0.0)
    {
        let already = processed.iter().any(|s| {
            matches!(
                s.category,
                category::EXTERNAL_DEVICE | category::PERIPHERAL_EXTERNAL | category::UPS
            ) && s.device_id.eq_ignore_ascii_case(&ext.device_id)
        });
        if !already {
            processed.push(TelemetrySample {
                device_id: ext.device_id.clone(),
                component_id: ext.device_id.clone(),
                sensor_id: format!("config:external:{}", ext.device_id),
                sensor_name: ext.name.clone(),
                provider: "UserConfig".into(),
                category: category::EXTERNAL_DEVICE,
                timestamp_utc: now_iso.clone(),
                monotonic_ticks,
                power_watts: Some(round_n(ext.watts, 2)),
                apparent_power_va: None,
                power_factor: None,
                voltage_volts: None,
                current_amps: None,
                cumulative_energy_wh: None,
                measurement_scope: scope::EXTERNAL_DEVICE_AC,
                measurement_type: measurement_type::USER_CONFIGURED,
                confidence: ConfidenceInfo::medium(
                    15.0,
                    format!("User-configured external device ({})", ext.category_label),
                ),
                sample_age: "00:00:00".into(),
                status: sensor_status::OK,
                calibration_version: config.calibration_version.clone(),
                diagnostic_detail: None,
                extra_metrics: None,
            });
        }
    }

    // 6. Sum DC, Monitors, External, Smart Meters
    let excluded_set: HashSet<String> = excluded_ids
        .iter()
        .map(|id| id.to_ascii_lowercase())
        .collect();

    let mut p_dc_watts = 0.0;
    let mut p_monitors_watts = 0.0;
    let mut p_external_watts = 0.0;
    let mut internal_usable_count = 0usize;
    let mut hw_watts = 0.0;
    let mut whole_setup_meter: Option<&TelemetrySample> = None;
    let mut pc_ac_meter: Option<&TelemetrySample> = None;

    for s in &processed {
        if excluded_set.contains(&s.sensor_id.to_ascii_lowercase()) {
            continue;
        }
        if !has_usable_watts(s) {
            continue;
        }
        let w = s.power_watts.unwrap_or(0.0);

        if s.measurement_scope == scope::WHOLE_SETUP_AC {
            whole_setup_meter = Some(s);
            continue;
        }
        if s.measurement_scope == scope::PC_AC {
            pc_ac_meter = Some(s);
            continue;
        }
        if s.category == category::MONITOR || s.measurement_scope == scope::MONITOR_AC {
            p_monitors_watts += w;
        } else if matches!(
            s.category,
            category::PERIPHERAL_EXTERNAL | category::EXTERNAL_DEVICE | category::UPS
        ) || s.measurement_scope == scope::EXTERNAL_DEVICE_AC
        {
            p_external_watts += w;
        } else if is_internal_dc_category(s.category) {
            p_dc_watts += w;
            internal_usable_count += 1;
            if s.measurement_type == measurement_type::HARDWARE_REPORTED {
                hw_watts += w;
            }
        }
    }

    let (load_fraction, mut psu_eta) = evaluate_psu(p_dc_watts, &config.psu, calibration);
    let mut p_pc_ac_watts = if p_dc_watts > 0.0 {
        p_dc_watts / psu_eta
    } else {
        0.0
    };

    if !config.psu.is_user_configured
        && config.psu.efficiency_tier == psu_tier::UNCERTIFIED
        && (config.psu.rated_watts - 450.0).abs() < 0.1
        && calibration.map_or(true, |c| c.sample_count <= 0)
    {
        dedup_notes.push(
            "Using uncalibrated generic 450W (~72% efficiency) PSU efficiency curve assumption."
                .to_string(),
        );
    }

    if config.operating_mode == operating_mode::HYBRID_CALIBRATION && p_pc_ac_watts > 0.0 {
        if let Some(cal) = calibration {
            let scale = resolve_workload_scale(cal, load_fraction);
            if (scale - 1.0).abs() > 1e-4 {
                p_pc_ac_watts *= scale;
                dedup_notes.push(format!(
                    "Applied HybridCalibration workload scale factor {scale:.3} (calibration v{}).",
                    cal.version
                ));
            }
        }
    }

    let mut p_psu_loss_watts = (p_pc_ac_watts - p_dc_watts).max(0.0);
    let mut p_total_watts = p_pc_ac_watts + p_monitors_watts + p_external_watts;

    let mut overall_type = if internal_usable_count == 0 {
        measurement_type::UNAVAILABLE
    } else {
        measurement_type::ESTIMATED
    };

    let hw_share = if p_dc_watts > 0.0 {
        (hw_watts / p_dc_watts).clamp(0.0, 1.0)
    } else {
        0.0
    };
    let mut overall_confidence = if internal_usable_count == 0 {
        ConfidenceInfo::none("No valid hardware or estimation telemetry available.")
    } else if hw_share >= 0.55 {
        ConfidenceInfo::medium(
            15.0,
            format!(
                "Direct CPU/GPU silicon telemetry ({:.0}% of DC load) + bounded component/PSU curve estimation",
                hw_share * 100.0
            ),
        )
    } else {
        ConfidenceInfo::medium(20.0, "Software estimation with bounded PSU curve")
    };

    if config.operating_mode == operating_mode::HARDWARE_MEASUREMENT {
        if let Some(m) = whole_setup_meter {
            p_total_watts = m.power_watts.unwrap_or(p_total_watts);
            p_pc_ac_watts = (p_total_watts - p_monitors_watts - p_external_watts).max(0.0);
            if p_dc_watts > 0.0 && p_pc_ac_watts > 0.0 {
                psu_eta = (p_dc_watts / p_pc_ac_watts).clamp(0.30, 0.99);
            }
            p_psu_loss_watts = (p_pc_ac_watts - p_dc_watts).max(0.0);
            overall_type = m.measurement_type;
            overall_confidence = m.confidence.clone();
        } else if let Some(m) = pc_ac_meter {
            p_pc_ac_watts = m.power_watts.unwrap_or(p_pc_ac_watts);
            if p_dc_watts > 0.0 && p_pc_ac_watts > 0.0 {
                psu_eta = (p_dc_watts / p_pc_ac_watts).clamp(0.30, 0.99);
            }
            p_psu_loss_watts = (p_pc_ac_watts - p_dc_watts).max(0.0);
            p_total_watts = p_pc_ac_watts + p_monitors_watts + p_external_watts;
            overall_type = m.measurement_type;
            overall_confidence = m.confidence.clone();
        }
    }

    PowerBreakdown {
        timestamp_utc: now_iso,
        monotonic_ticks,
        p_dc_watts: round_n(p_dc_watts, 3),
        p_pc_ac_watts: round_n(p_pc_ac_watts, 3),
        p_psu_loss_watts: round_n(p_psu_loss_watts, 3),
        p_monitors_watts: round_n(p_monitors_watts, 3),
        p_external_watts: round_n(p_external_watts, 3),
        p_total_watts: round_n(p_total_watts, 3),
        psu_efficiency: round_n(psu_eta, 4),
        psu_load_fraction: round_n(load_fraction, 4),
        operating_mode: config.operating_mode,
        deduplication_notes: dedup_notes,
        excluded_sensor_ids: excluded_ids,
        component_samples: processed,
        overall_measurement_type: overall_type,
        overall_confidence,
    }
}

fn resolve_workload_scale(cal: &CalibrationProfile, load_fraction: f64) -> f64 {
    let tag = if load_fraction < 0.15 {
        "Idle"
    } else if load_fraction < 0.45 {
        "Office"
    } else {
        "Gaming"
    };
    cal.workload_scale_factors
        .get(tag)
        .or_else(|| cal.workload_scale_factors.get("Default"))
        .copied()
        .filter(|v| v.is_finite() && *v > 0.5 && *v < 1.8)
        .unwrap_or(1.0)
}

// ---- Energy Integrator ----

pub struct EnergyIntegrator {
    max_gap_seconds: f64,
    tick_frequency: f64,
    counter_wrap_limit_wh: f64,
    previous: Option<(String, i64, f64)>, // (timestamp_utc, monotonic_ticks, p_total_watts)
    last_counter_wh: Option<f64>,
    is_suspended: bool,
    suspended_at_utc: Option<String>,
}

impl EnergyIntegrator {
    pub fn new(policy: i32, tick_frequency: i64) -> Self {
        Self {
            max_gap_seconds: sampling_policy::max_gap_seconds(policy),
            tick_frequency: (tick_frequency.max(1)) as f64,
            counter_wrap_limit_wh: 4_294_967.296,
            previous: None,
            last_counter_wh: None,
            is_suspended: false,
            suspended_at_utc: None,
        }
    }

    pub fn reset(&mut self, policy: i32) {
        self.max_gap_seconds = sampling_policy::max_gap_seconds(policy);
        self.previous = None;
        self.last_counter_wh = None;
        self.is_suspended = false;
        self.suspended_at_utc = None;
    }

    pub fn on_suspend(&mut self, utc_iso: String) {
        self.is_suspended = true;
        self.suspended_at_utc = self
            .previous
            .as_ref()
            .map(|p| p.0.clone())
            .or(Some(utc_iso));
        self.previous = None;
    }

    pub fn on_resume(&mut self, utc_iso: String) -> EnergyGapRecord {
        let start = self
            .suspended_at_utc
            .take()
            .or_else(|| self.previous.as_ref().map(|p| p.0.clone()))
            .unwrap_or_else(|| utc_iso.clone());
        self.is_suspended = false;
        self.previous = None;
        EnergyGapRecord {
            id: Uuid::new_v4().simple().to_string(),
            start_utc: start,
            end_utc: utc_iso,
            reason: gap_reason::SLEEP_OR_HIBERNATE,
            unmeasured_estimate_flag: false,
            note: "System sleep/hibernate period isolated without power extrapolation.".into(),
        }
    }

    pub fn reconcile_startup_gap(
        &self,
        last_persisted_ms: Option<i64>,
        startup_utc: DateTime<Utc>,
        had_clean_shutdown: bool,
    ) -> Option<EnergyGapRecord> {
        let prev_ms = last_persisted_ms?;
        let gap_sec = (startup_utc.timestamp_millis() - prev_ms) as f64 / 1000.0;
        if gap_sec <= self.max_gap_seconds {
            return None;
        }
        let reason = if had_clean_shutdown {
            gap_reason::SHUTDOWN_OR_RESTART
        } else {
            gap_reason::CRASH_OR_POWER_LOSS
        };
        let note = if had_clean_shutdown {
            format!("Clean shutdown/restart offline interval ({gap_sec:.1}s) recorded as unmeasured gap.")
        } else {
            format!("Unexpected crash or power loss offline interval ({gap_sec:.1}s) detected on startup.")
        };
        Some(EnergyGapRecord {
            id: Uuid::new_v4().simple().to_string(),
            start_utc: unix_ms_to_rfc3339(prev_ms),
            end_utc: format_utc_rfc3339(startup_utc),
            reason,
            unmeasured_estimate_flag: false,
            note,
        })
    }

    pub fn integrate(
        &mut self,
        current: &PowerBreakdown,
        external_counter_wh: Option<f64>,
    ) -> EnergyDeltaResult {
        let valid = current.overall_measurement_type != measurement_type::UNAVAILABLE
            && current.p_total_watts.is_finite()
            && current.p_total_watts >= 0.0
            && current.p_total_watts <= 50_000.0;

        if self.is_suspended {
            let start = self
                .suspended_at_utc
                .take()
                .unwrap_or_else(|| current.timestamp_utc.clone());
            self.is_suspended = false;
            self.previous = if valid {
                Some((
                    current.timestamp_utc.clone(),
                    current.monotonic_ticks,
                    current.p_total_watts,
                ))
            } else {
                None
            };
            if let Some(c) = external_counter_wh.filter(|v| v.is_finite() && *v >= 0.0) {
                self.last_counter_wh = Some(c);
            }
            return EnergyDeltaResult {
                delta_kwh: 0.0,
                delta_time_seconds: 0.0,
                integration_method: integration_method::GAP_SKIPPED,
                gap_record: Some(EnergyGapRecord {
                    id: Uuid::new_v4().simple().to_string(),
                    start_utc: start,
                    end_utc: current.timestamp_utc.clone(),
                    reason: gap_reason::SLEEP_OR_HIBERNATE,
                    unmeasured_estimate_flag: false,
                    note: "Resumed from system sleep/hibernate without extrapolating pre-sleep power.".into(),
                }),
                counter_reset_detected: false,
            };
        }

        if !valid {
            let start = self
                .previous
                .as_ref()
                .map(|p| p.0.clone())
                .unwrap_or_else(|| current.timestamp_utc.clone());
            self.previous = None;
            return EnergyDeltaResult {
                delta_kwh: 0.0,
                delta_time_seconds: 0.0,
                integration_method: integration_method::GAP_SKIPPED,
                gap_record: Some(EnergyGapRecord {
                    id: Uuid::new_v4().simple().to_string(),
                    start_utc: start,
                    end_utc: current.timestamp_utc.clone(),
                    reason: gap_reason::SENSOR_DISCONNECTED,
                    unmeasured_estimate_flag: false,
                    note: "Power sample unavailable or invalid; skipped trapezoidal integration.".into(),
                }),
                counter_reset_detected: false,
            };
        }

        let Some((prev_ts, prev_ticks, prev_watts)) = self.previous.clone() else {
            self.previous = Some((
                current.timestamp_utc.clone(),
                current.monotonic_ticks,
                current.p_total_watts,
            ));
            if let Some(c) = external_counter_wh.filter(|v| v.is_finite() && *v >= 0.0) {
                self.last_counter_wh = Some(c);
            }
            return EnergyDeltaResult {
                delta_kwh: 0.0,
                delta_time_seconds: 0.0,
                integration_method: integration_method::TRAPEZOIDAL,
                gap_record: None,
                counter_reset_detected: false,
            };
        };

        let dt_sec = if current.monotonic_ticks >= prev_ticks {
            (current.monotonic_ticks - prev_ticks) as f64 / self.tick_frequency
        } else {
            -1.0
        };

        if !dt_sec.is_finite() || dt_sec <= 0.0 {
            self.previous = Some((
                current.timestamp_utc.clone(),
                current.monotonic_ticks,
                current.p_total_watts,
            ));
            return EnergyDeltaResult {
                delta_kwh: 0.0,
                delta_time_seconds: 0.0,
                integration_method: integration_method::GAP_SKIPPED,
                gap_record: None,
                counter_reset_detected: false,
            };
        }

        let curr_watts = current.p_total_watts;
        if let Some(curr_c) = external_counter_wh.filter(|v| v.is_finite() && *v >= 0.0) {
            if let Some(prev_c) = self.last_counter_wh {
                if curr_c >= prev_c {
                    let delta_kwh = (curr_c - prev_c) / 1000.0;
                    self.last_counter_wh = Some(curr_c);
                    self.previous = Some((current.timestamp_utc.clone(), current.monotonic_ticks, curr_watts));
                    return EnergyDeltaResult {
                        delta_kwh,
                        delta_time_seconds: dt_sec,
                        integration_method: integration_method::HARDWARE_COUNTER,
                        gap_record: None,
                        counter_reset_detected: false,
                    };
                }
                if prev_c > 0.9 * self.counter_wrap_limit_wh && curr_c < 0.1 * self.counter_wrap_limit_wh {
                    let delta_kwh = ((self.counter_wrap_limit_wh - prev_c) + curr_c) / 1000.0;
                    self.last_counter_wh = Some(curr_c);
                    self.previous = Some((current.timestamp_utc.clone(), current.monotonic_ticks, curr_watts));
                    return EnergyDeltaResult {
                        delta_kwh,
                        delta_time_seconds: dt_sec,
                        integration_method: integration_method::COUNTER_WRAPPED,
                        gap_record: None,
                        counter_reset_detected: false,
                    };
                }
                self.last_counter_wh = Some(curr_c);
                if dt_sec <= self.max_gap_seconds {
                    let delta_kwh = ((prev_watts + curr_watts) / 2.0) * dt_sec / 3_600_000.0;
                    self.previous = Some((current.timestamp_utc.clone(), current.monotonic_ticks, curr_watts));
                    return EnergyDeltaResult {
                        delta_kwh,
                        delta_time_seconds: dt_sec,
                        integration_method: integration_method::TRAPEZOIDAL,
                        gap_record: None,
                        counter_reset_detected: true,
                    };
                }
            }
            self.last_counter_wh = Some(curr_c);
        }

        if dt_sec > self.max_gap_seconds {
            self.previous = Some((current.timestamp_utc.clone(), current.monotonic_ticks, curr_watts));
            return EnergyDeltaResult {
                delta_kwh: 0.0,
                delta_time_seconds: dt_sec,
                integration_method: integration_method::GAP_SKIPPED,
                gap_record: Some(EnergyGapRecord {
                    id: Uuid::new_v4().simple().to_string(),
                    start_utc: prev_ts,
                    end_utc: current.timestamp_utc.clone(),
                    reason: gap_reason::SENSOR_DISCONNECTED,
                    unmeasured_estimate_flag: false,
                    note: format!(
                        "Sampling gap of {dt_sec:.1}s exceeded MaxGapSeconds ({:.1}s); pre-gap power was not extrapolated.",
                        self.max_gap_seconds
                    ),
                }),
                counter_reset_detected: false,
            };
        }

        let delta_kwh = ((prev_watts + curr_watts) / 2.0) * dt_sec / 3_600_000.0;
        self.previous = Some((current.timestamp_utc.clone(), current.monotonic_ticks, curr_watts));
        EnergyDeltaResult {
            delta_kwh,
            delta_time_seconds: dt_sec,
            integration_method: integration_method::TRAPEZOIDAL,
            gap_record: None,
            counter_reset_detected: false,
        }
    }
}

// ---- Power State Detector (3-sample hysteresis) ----

pub struct PowerStateDetector {
    history: VecDeque<i32>,
    hysteresis: usize,
    current_state: i32,
}

impl PowerStateDetector {
    pub fn new(hysteresis: usize) -> Self {
        Self {
            history: VecDeque::with_capacity(hysteresis.max(1) + 1),
            hysteresis: hysteresis.max(1),
            current_state: power_state::UNKNOWN,
        }
    }

    pub fn update(
        &mut self,
        breakdown: &PowerBreakdown,
        app_attr: Option<&AppAttributionResult>,
    ) -> i32 {
        let cand = classify_instant(breakdown, app_attr);
        self.history.push_back(cand);
        while self.history.len() > self.hysteresis {
            self.history.pop_front();
        }
        if self.current_state == power_state::UNKNOWN
            || self.history.iter().all(|&s| s == cand)
        {
            self.current_state = cand;
        }
        self.current_state
    }
}

fn classify_instant(
    breakdown: &PowerBreakdown,
    app_attr: Option<&AppAttributionResult>,
) -> i32 {
    if breakdown.p_pc_ac_watts <= 0.0 && breakdown.p_dc_watts <= 0.0 {
        return power_state::UNKNOWN;
    }
    if breakdown.p_pc_ac_watts < 8.0 {
        return power_state::SLEEP_OR_STANDBY;
    }

    let mut cpu_power = 0.0f64;
    let mut gpu_power = 0.0f64;
    let mut cpu_util: Option<f64> = None;
    let mut gpu_util: Option<f64> = None;

    for s in &breakdown.component_samples {
        if s.category == category::CPU_PACKAGE {
            if let Some(w) = s.power_watts {
                cpu_power = cpu_power.max(w);
            }
        } else if s.category == category::GPU_BOARD {
            if let Some(w) = s.power_watts {
                gpu_power = gpu_power.max(w);
            }
        }
        if let Some(ref m) = s.extra_metrics {
            if let Some(&u) = m.get("cpu_utilization_pct") {
                cpu_util = Some(cpu_util.unwrap_or(0.0).max(u));
            }
            if let Some(&u) = m.get("gpu_utilization_pct") {
                gpu_util = Some(gpu_util.unwrap_or(0.0).max(u));
            }
        }
    }

    if let Some(app) = app_attr {
        if !app.apps.is_empty() {
            let sum_cpu: f64 = app.apps.iter().map(|a| a.cpu_percent).sum();
            let max_gpu: f64 = app.apps.iter().map(|a| a.gpu_percent).fold(0.0, f64::max);
            cpu_util.get_or_insert(sum_cpu);
            gpu_util.get_or_insert(max_gpu);
        }
    }

    let eff_cpu = cpu_util.unwrap_or(0.0);
    let eff_gpu = gpu_util.unwrap_or(0.0);

    if gpu_power >= 45.0 || eff_gpu >= 55.0 {
        if eff_cpu >= 75.0 || cpu_power >= 65.0 {
            return power_state::RENDERING_OR_COMPUTE;
        }
        return power_state::GAMING_OR_3D;
    }
    if cpu_power >= 50.0 || eff_cpu >= 60.0 {
        return power_state::RENDERING_OR_COMPUTE;
    }
    if breakdown.p_pc_ac_watts >= 35.0 || eff_cpu >= 12.0 || eff_gpu >= 12.0 {
        return power_state::BROWSING_OR_OFFICE;
    }
    power_state::IDLE
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn psu_curve_interpolation_bounds() {
        let psu = PsuConfig::default(); // 450W Uncertified
        let (load, eff) = evaluate_psu(90.0, &psu, None); // 20% load -> 0.72
        assert!((load - 0.20).abs() < 1e-6);
        assert!((eff - 0.72).abs() < 1e-6);
    }

    #[test]
    fn cpu_package_deduplicates_core_subdomain() {
        let now = Utc::now();
        let iso = format_utc_rfc3339(now);
        let samples = vec![
            TelemetrySample {
                device_id: "emi:RAPL_Package0".into(),
                component_id: "cpu:RAPL_Package0".into(),
                sensor_id: "emi:RAPL_Package0_PKG:power".into(),
                sensor_name: "CPU Package".into(),
                provider: "WindowsEnergyMeter".into(),
                category: category::CPU_PACKAGE,
                timestamp_utc: iso.clone(),
                monotonic_ticks: 100,
                power_watts: Some(40.0),
                apparent_power_va: None,
                power_factor: None,
                voltage_volts: None,
                current_amps: None,
                cumulative_energy_wh: None,
                measurement_scope: scope::CPU_PACKAGE,
                measurement_type: measurement_type::HARDWARE_REPORTED,
                confidence: ConfidenceInfo::high(4.0, "RAPL"),
                sample_age: "00:00:00".into(),
                status: sensor_status::OK,
                calibration_version: "uncalibrated-v1".into(),
                diagnostic_detail: None,
                extra_metrics: None,
            },
            TelemetrySample {
                device_id: "emi:RAPL_Package0".into(),
                component_id: "cpu:RAPL_Package0".into(),
                sensor_id: "emi:RAPL_Package0_PP0:power".into(),
                sensor_name: "CPU Cores".into(),
                provider: "WindowsEnergyMeter".into(),
                category: category::CPU_CORE,
                timestamp_utc: iso,
                monotonic_ticks: 100,
                power_watts: Some(30.0),
                apparent_power_va: None,
                power_factor: None,
                voltage_volts: None,
                current_amps: None,
                cumulative_energy_wh: None,
                measurement_scope: scope::CPU_CORE,
                measurement_type: measurement_type::HARDWARE_REPORTED,
                confidence: ConfidenceInfo::high(4.0, "RAPL"),
                sample_age: "00:00:00".into(),
                status: sensor_status::OK,
                calibration_version: "uncalibrated-v1".into(),
                diagnostic_detail: None,
                extra_metrics: None,
            },
        ];
        let bd = compute_power_breakdown(&samples, &PowerModelConfig::default(), None, now, 100);
        assert!((bd.p_dc_watts - 40.0).abs() < 1e-3);
        assert!(bd.excluded_sensor_ids.iter().any(|id| id == "emi:RAPL_Package0_PP0:power"));
    }
}

