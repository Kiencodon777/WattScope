use crate::models::*;
use crate::options::to_wide_null;
use chrono::{DateTime, Utc};
use std::collections::HashMap;
use windows_sys::Win32::System::Performance::{
    PdhAddEnglishCounterW, PdhCloseQuery, PdhCollectQueryData, PdhEnumObjectItemsW,
    PdhGetFormattedCounterValue, PdhOpenQueryW, PDH_FMT_COUNTERVALUE, PDH_FMT_DOUBLE,
};

type PdhQuery = isize;
type PdhCounter = isize;

const ERROR_SUCCESS: u32 = 0;
const PDH_MORE_DATA: u32 = 0x800007D2;

struct EnergyInstance {
    instance_name: String,
    package_key: String,
    power_counter: PdhCounter,
    energy_counter: Option<PdhCounter>,
}

struct PowerMeterInstance {
    instance_name: String,
    power_counter: PdhCounter,
}

pub struct WindowsEnergyMeterProvider {
    query: PdhQuery,
    energy_instances: Vec<EnergyInstance>,
    power_instances: Vec<PowerMeterInstance>,
    cpu_util_counter: Option<PdhCounter>,
    disk_busy_counters: HashMap<i32, PdhCounter>,
}

unsafe impl Send for WindowsEnergyMeterProvider {}

impl WindowsEnergyMeterProvider {
    pub fn new() -> Self {
        Self {
            query: 0,
            energy_instances: Vec::new(),
            power_instances: Vec::new(),
            cpu_util_counter: None,
            disk_busy_counters: HashMap::new(),
        }
    }

    pub fn initialize(&mut self) {
        self.close();
        unsafe {
            let mut q: PdhQuery = 0;
            if PdhOpenQueryW(std::ptr::null(), 0, &mut q) != ERROR_SUCCESS || q == 0 {
                return;
            }
            self.query = q;

            // 1. Energy Meter (Intel/AMD RAPL domains via Windows EMI, non-Admin)
            for inst in enum_pdh_instances("Energy Meter") {
                if inst.eq_ignore_ascii_case("_Total") {
                    continue;
                }
                let p_path = format!(r"\Energy Meter({inst})\Power");
                if let Some(p_cnt) = add_english_counter(self.query, &p_path) {
                    let e_path = format!(r"\Energy Meter({inst})\Energy");
                    let e_cnt = add_english_counter(self.query, &e_path);
                    let pkg = extract_package_key(&inst);
                    self.energy_instances.push(EnergyInstance {
                        instance_name: inst,
                        package_key: pkg,
                        power_counter: p_cnt,
                        energy_counter: e_cnt,
                    });
                }
            }

            // 2. ACPI Power Meter (optional)
            for inst in enum_pdh_instances("Power Meter") {
                let p_path = format!(r"\Power Meter({inst})\Power");
                if let Some(p_cnt) = add_english_counter(self.query, &p_path) {
                    self.power_instances.push(PowerMeterInstance {
                        instance_name: inst,
                        power_counter: p_cnt,
                    });
                }
            }

            // 3. CPU Utility %
            self.cpu_util_counter =
                add_english_counter(self.query, r"\Processor Information(_Total)\% Processor Utility")
                    .or_else(|| add_english_counter(self.query, r"\Processor(_Total)\% Processor Time"));

            // 4. PhysicalDisk % Disk Time
            for inst in enum_pdh_instances("PhysicalDisk") {
                if inst.eq_ignore_ascii_case("_Total") {
                    continue;
                }
                let first_tok = inst.split_whitespace().next().unwrap_or("");
                if let Ok(disk_idx) = first_tok.parse::<i32>() {
                    if !self.disk_busy_counters.contains_key(&disk_idx) {
                        let d_path = format!(r"\PhysicalDisk({inst})\% Disk Time");
                        if let Some(cnt) = add_english_counter(self.query, &d_path) {
                            self.disk_busy_counters.insert(disk_idx, cnt);
                        }
                    }
                }
            }

            // Prime first PDH sample
            PdhCollectQueryData(self.query);
        }
    }

    pub fn poll(
        &mut self,
        now_utc: DateTime<Utc>,
        ticks: i64,
    ) -> (Vec<TelemetrySample>, f64, HashMap<i32, f64>) {
        let mut samples = Vec::new();
        let mut cpu_util = 0.0;
        let mut disk_busy = HashMap::new();

        if self.query == 0 {
            return (samples, cpu_util, disk_busy);
        }

        unsafe {
            if PdhCollectQueryData(self.query) != ERROR_SUCCESS {
                return (samples, cpu_util, disk_busy);
            }
        }

        let now_iso = format_utc_rfc3339(now_utc);

        for inst in &self.energy_instances {
            let raw_mw = read_pdh_double(inst.power_counter).unwrap_or(0.0);
            let raw_pwh = inst
                .energy_counter
                .and_then(read_pdh_double)
                .unwrap_or(0.0);

            let (cat, mscope, friendly) = map_energy_domain(&inst.instance_name);
            let inactive = raw_mw <= 0.0 && raw_pwh <= 0.0;

            if inactive {
                samples.push(TelemetrySample {
                    device_id: format!("emi:{}", inst.package_key),
                    component_id: format!("cpu:{}", inst.package_key),
                    sensor_id: format!("emi:{}:power", inst.instance_name),
                    sensor_name: friendly,
                    provider: "WindowsEnergyMeter".into(),
                    category: cat,
                    timestamp_utc: now_iso.clone(),
                    monotonic_ticks: ticks,
                    power_watts: None,
                    apparent_power_va: None,
                    power_factor: None,
                    voltage_volts: None,
                    current_amps: None,
                    cumulative_energy_wh: None,
                    measurement_scope: mscope,
                    measurement_type: measurement_type::UNAVAILABLE,
                    confidence: ConfidenceInfo::none(
                        "RAPL domain counter is 0 mW and 0 pWh (domain unsupported or fused off on this CPU)",
                    ),
                    sample_age: "00:00:00".into(),
                    status: sensor_status::UNSUPPORTED,
                    calibration_version: "uncalibrated-v1".into(),
                    diagnostic_detail: Some(format!(
                        "Energy Meter instance '{}' returned 0 mW / 0 pWh (inactive or unsupported RAPL domain)",
                        inst.instance_name
                    )),
                    extra_metrics: None,
                });
                continue;
            }

            let watts = raw_mw / 1000.0;
            let energy_wh = raw_pwh * 1e-12;
            let diag = if cat == category::CPU_CORE || cat == category::CPU_IGPU {
                format!("Sub-domain of {}_PKG (excluded when CpuPackage is active)", inst.package_key)
            } else {
                "Windows Energy Meter RAPL hardware counter".to_string()
            };

            samples.push(TelemetrySample {
                device_id: format!("emi:{}", inst.package_key),
                component_id: format!("cpu:{}", inst.package_key),
                sensor_id: format!("emi:{}:power", inst.instance_name),
                sensor_name: friendly,
                provider: "WindowsEnergyMeter".into(),
                category: cat,
                timestamp_utc: now_iso.clone(),
                monotonic_ticks: ticks,
                power_watts: Some(watts),
                apparent_power_va: None,
                power_factor: None,
                voltage_volts: None,
                current_amps: None,
                cumulative_energy_wh: if energy_wh > 0.0 { Some(energy_wh) } else { None },
                measurement_scope: mscope,
                measurement_type: measurement_type::HARDWARE_REPORTED,
                confidence: ConfidenceInfo::high(4.0, "Windows Energy Meter (RAPL silicon telemetry, non-Admin)"),
                sample_age: "00:00:00".into(),
                status: sensor_status::OK,
                calibration_version: "uncalibrated-v1".into(),
                diagnostic_detail: Some(diag),
                extra_metrics: None,
            });
        }

        for pm in &self.power_instances {
            let watts = read_pdh_double(pm.power_counter).unwrap_or(0.0) / 1000.0;
            if watts <= 0.0 {
                continue;
            }
            samples.push(TelemetrySample {
                device_id: format!("acpi-pmi:{}", pm.instance_name),
                component_id: format!("system:{}", pm.instance_name),
                sensor_id: format!("pmi:{}:power", pm.instance_name),
                sensor_name: format!("ACPI Power Meter ({})", pm.instance_name),
                provider: "WindowsEnergyMeter".into(),
                category: category::SYSTEM_TOTAL,
                timestamp_utc: now_iso.clone(),
                monotonic_ticks: ticks,
                power_watts: Some(watts),
                apparent_power_va: None,
                power_factor: None,
                voltage_volts: None,
                current_amps: None,
                cumulative_energy_wh: None,
                measurement_scope: scope::SYSTEM_DC,
                measurement_type: measurement_type::HARDWARE_REPORTED,
                confidence: ConfidenceInfo::high(5.0, "Windows ACPI Power Meter Interface"),
                sample_age: "00:00:00".into(),
                status: sensor_status::OK,
                calibration_version: "uncalibrated-v1".into(),
                diagnostic_detail: Some("Windows ACPI Power Meter counter".into()),
                extra_metrics: None,
            });
        }

        if let Some(cnt) = self.cpu_util_counter {
            if let Some(v) = read_pdh_double(cnt) {
                cpu_util = v.clamp(0.0, 100.0);
            }
        }

        for (&idx, &cnt) in &self.disk_busy_counters {
            if let Some(v) = read_pdh_double(cnt) {
                disk_busy.insert(idx, v.clamp(0.0, 100.0));
            }
        }

        (samples, cpu_util, disk_busy)
    }

    fn close(&mut self) {
        if self.query != 0 {
            unsafe {
                PdhCloseQuery(self.query);
            }
            self.query = 0;
        }
        self.energy_instances.clear();
        self.power_instances.clear();
        self.cpu_util_counter = None;
        self.disk_busy_counters.clear();
    }
}

impl Drop for WindowsEnergyMeterProvider {
    fn drop(&mut self) {
        self.close();
    }
}

fn add_english_counter(query: PdhQuery, path: &str) -> Option<PdhCounter> {
    let w = to_wide_null(path);
    let mut counter: PdhCounter = 0;
    let rc = unsafe { PdhAddEnglishCounterW(query, w.as_ptr(), 0, &mut counter) };
    if rc == ERROR_SUCCESS && counter != 0 {
        Some(counter)
    } else {
        None
    }
}

fn read_pdh_double(counter: PdhCounter) -> Option<f64> {
    let mut val: PDH_FMT_COUNTERVALUE = unsafe { std::mem::zeroed() };
    let rc = unsafe {
        PdhGetFormattedCounterValue(counter, PDH_FMT_DOUBLE, std::ptr::null_mut(), &mut val)
    };
    if rc == ERROR_SUCCESS {
        let d = unsafe { val.Anonymous.doubleValue };
        if d.is_finite() {
            return Some(d);
        }
    }
    None
}

fn enum_pdh_instances(object_name: &str) -> Vec<String> {
    let obj_w = to_wide_null(object_name);
    let mut counter_len: u32 = 0;
    let mut inst_len: u32 = 0;
    let rc = unsafe {
        PdhEnumObjectItemsW(
            std::ptr::null(),
            std::ptr::null(),
            obj_w.as_ptr(),
            std::ptr::null_mut(),
            &mut counter_len,
            std::ptr::null_mut(),
            &mut inst_len,
            400, // PERF_DETAIL_WIZARD
            0,
        )
    };
    if rc != PDH_MORE_DATA || inst_len == 0 {
        return Vec::new();
    }
    let mut counters = vec![0u16; counter_len.max(1) as usize];
    let mut instances = vec![0u16; inst_len as usize];
    let rc2 = unsafe {
        PdhEnumObjectItemsW(
            std::ptr::null(),
            std::ptr::null(),
            obj_w.as_ptr(),
            counters.as_mut_ptr(),
            &mut counter_len,
            instances.as_mut_ptr(),
            &mut inst_len,
            400,
            0,
        )
    };
    if rc2 != ERROR_SUCCESS {
        return Vec::new();
    }

    let mut out = Vec::new();
    let mut start = 0usize;
    while start < instances.len() {
        if instances[start] == 0 {
            break;
        }
        let mut end = start;
        while end < instances.len() && instances[end] != 0 {
            end += 1;
        }
        let s = String::from_utf16_lossy(&instances[start..end]);
        if !s.is_empty() && !out.iter().any(|x: &String| x.eq_ignore_ascii_case(&s)) {
            out.push(s);
        }
        start = end + 1;
    }
    out
}

fn extract_package_key(inst: &str) -> String {
    match inst.rfind('_') {
        Some(idx) if idx > 0 => inst[..idx].to_string(),
        _ => inst.to_string(),
    }
}

fn map_energy_domain(inst: &str) -> (i32, i32, String) {
    let up = inst.to_ascii_uppercase();
    if up.ends_with("_PKG") {
        (category::CPU_PACKAGE, scope::CPU_PACKAGE, format!("CPU Package ({inst})"))
    } else if up.ends_with("_PP0") {
        (category::CPU_CORE, scope::CPU_CORE, format!("CPU Cores PP0 ({inst})"))
    } else if up.ends_with("_PP1") {
        (category::CPU_IGPU, scope::CPU_UNCORE, format!("CPU iGPU/Uncore PP1 ({inst})"))
    } else if up.ends_with("_DRAM") {
        (category::CPU_DRAM, scope::CPU_DRAM, format!("CPU DRAM RAPL ({inst})"))
    } else {
        (category::CPU_PACKAGE, scope::COMPONENT, format!("Energy Meter ({inst})"))
    }
}
