use crate::models::*;
use crate::options::to_wide_null;
use chrono::{DateTime, Utc};
use std::collections::HashMap;
use std::ffi::{c_char, c_int, c_uint, c_void};
use windows_sys::Win32::Foundation::{FreeLibrary, HMODULE};
use windows_sys::Win32::System::LibraryLoader::{GetProcAddress, LoadLibraryW};

const NVML_SUCCESS: c_int = 0;
const NVML_ERROR_NOT_SUPPORTED: c_int = 3;
const NVML_ERROR_GPU_IS_LOST: c_int = 15;
const NVML_ERROR_RESET_REQUIRED: c_int = 16;

const NVML_CLOCK_GRAPHICS: c_int = 0;
const NVML_CLOCK_MEM: c_int = 2;
const NVML_TEMP_GPU: c_int = 0;
const NVML_TOTAL_POWER_SAMPLES: c_int = 0;

const NVML_VALUE_TYPE_DOUBLE: c_int = 0;
const NVML_VALUE_TYPE_UNSIGNED_INT: c_int = 1;
const NVML_VALUE_TYPE_UNSIGNED_LONG: c_int = 2;
const NVML_VALUE_TYPE_UNSIGNED_LONG_LONG: c_int = 3;
const NVML_VALUE_TYPE_SIGNED_LONG_LONG: c_int = 4;
const FRESHNESS_WINDOW_US: u64 = 5_000_000;

#[repr(C)]
#[derive(Copy, Clone, Default)]
struct NvmlUtilization {
    gpu: c_uint,
    memory: c_uint,
}

#[repr(C)]
#[derive(Copy, Clone)]
union NvmlValue {
    d_val: f64,
    ui_val: u32,
    ul_val: u32, // Windows unsigned long is 32-bit
    ull_val: u64,
    sll_val: i64,
}

#[repr(C)]
#[derive(Copy, Clone)]
struct NvmlSample {
    time_stamp: u64,
    sample_value: NvmlValue,
}

#[repr(C)]
#[derive(Copy, Clone)]
struct NvmlPciInfo {
    bus_id_legacy: [u8; 16],
    domain: u32,
    bus: u32,
    device: u32,
    pci_device_id: u32,
    pci_sub_system_id: u32,
    bus_id: [u8; 32],
}

type FnInitV2 = unsafe extern "C" fn() -> c_int;
type FnShutdown = unsafe extern "C" fn() -> c_int;
type FnDeviceGetCountV2 = unsafe extern "C" fn(*mut c_uint) -> c_int;
type FnDeviceGetHandleByIndexV2 = unsafe extern "C" fn(c_uint, *mut *mut c_void) -> c_int;
type FnDeviceGetName = unsafe extern "C" fn(*mut c_void, *mut c_char, c_uint) -> c_int;
type FnDeviceGetPowerUsage = unsafe extern "C" fn(*mut c_void, *mut c_uint) -> c_int;
type FnDeviceGetPowerLimit = unsafe extern "C" fn(*mut c_void, *mut c_uint) -> c_int;
type FnDeviceGetUtil = unsafe extern "C" fn(*mut c_void, *mut NvmlUtilization) -> c_int;
type FnDeviceGetClock = unsafe extern "C" fn(*mut c_void, c_int, *mut c_uint) -> c_int;
type FnDeviceGetTemp = unsafe extern "C" fn(*mut c_void, c_int, *mut c_uint) -> c_int;
type FnDeviceGetFan = unsafe extern "C" fn(*mut c_void, *mut c_uint) -> c_int;
type FnDeviceGetPciV3 = unsafe extern "C" fn(*mut c_void, *mut NvmlPciInfo) -> c_int;
type FnDeviceGetSamples = unsafe extern "C" fn(
    *mut c_void,
    c_int,
    u64,
    *mut c_int,
    *mut c_uint,
    *mut NvmlSample,
) -> c_int;

pub struct NvmlGpuProvider {
    module: HMODULE,
    initialized: bool,
    last_sample_ts: HashMap<usize, u64>,
    tdr_backoff_until_ms: i64,
    tdr_failures: u32,
    init_v2: Option<FnInitV2>,
    shutdown: Option<FnShutdown>,
    get_count: Option<FnDeviceGetCountV2>,
    get_handle: Option<FnDeviceGetHandleByIndexV2>,
    get_name: Option<FnDeviceGetName>,
    get_power: Option<FnDeviceGetPowerUsage>,
    get_enforced_limit: Option<FnDeviceGetPowerLimit>,
    get_mgmt_limit: Option<FnDeviceGetPowerLimit>,
    get_util: Option<FnDeviceGetUtil>,
    get_clock: Option<FnDeviceGetClock>,
    get_max_clock: Option<FnDeviceGetClock>,
    get_temp: Option<FnDeviceGetTemp>,
    get_fan: Option<FnDeviceGetFan>,
    get_pci: Option<FnDeviceGetPciV3>,
    get_samples: Option<FnDeviceGetSamples>,
}

unsafe impl Send for NvmlGpuProvider {}

impl NvmlGpuProvider {
    pub fn new() -> Self {
        Self {
            module: std::ptr::null_mut(),
            initialized: false,
            last_sample_ts: HashMap::new(),
            tdr_backoff_until_ms: 0,
            tdr_failures: 0,
            init_v2: None,
            shutdown: None,
            get_count: None,
            get_handle: None,
            get_name: None,
            get_power: None,
            get_enforced_limit: None,
            get_mgmt_limit: None,
            get_util: None,
            get_clock: None,
            get_max_clock: None,
            get_temp: None,
            get_fan: None,
            get_pci: None,
            get_samples: None,
        }
    }

    pub fn initialize(&mut self) {
        if self.module.is_null() {
            self.module = load_nvml_dll();
            if self.module.is_null() {
                return;
            }
            unsafe {
                self.init_v2 = load_sym(self.module, b"nvmlInit_v2\0");
                self.shutdown = load_sym(self.module, b"nvmlShutdown\0");
                self.get_count = load_sym(self.module, b"nvmlDeviceGetCount_v2\0");
                self.get_handle = load_sym(self.module, b"nvmlDeviceGetHandleByIndex_v2\0");
                self.get_name = load_sym(self.module, b"nvmlDeviceGetName\0");
                self.get_power = load_sym(self.module, b"nvmlDeviceGetPowerUsage\0");
                self.get_enforced_limit = load_sym(self.module, b"nvmlDeviceGetEnforcedPowerLimit\0");
                self.get_mgmt_limit = load_sym(self.module, b"nvmlDeviceGetPowerManagementLimit\0");
                self.get_util = load_sym(self.module, b"nvmlDeviceGetUtilizationRates\0");
                self.get_clock = load_sym(self.module, b"nvmlDeviceGetClockInfo\0");
                self.get_max_clock = load_sym(self.module, b"nvmlDeviceGetMaxClockInfo\0");
                self.get_temp = load_sym(self.module, b"nvmlDeviceGetTemperature\0");
                self.get_fan = load_sym(self.module, b"nvmlDeviceGetFanSpeed\0");
                self.get_pci = load_sym(self.module, b"nvmlDeviceGetPciInfo_v3\0");
                self.get_samples = load_sym(self.module, b"nvmlDeviceGetSamples\0");
            }
        }
        if !self.initialized {
            if let Some(init_fn) = self.init_v2 {
                if unsafe { init_fn() } == NVML_SUCCESS {
                    self.initialized = true;
                    self.tdr_failures = 0;
                }
            }
        }
    }

    pub fn refresh_topology(&mut self) {
        self.shutdown_nvml();
        self.tdr_failures = 0;
        self.tdr_backoff_until_ms = 0;
        self.initialize();
    }

    pub fn poll(&mut self, now_utc: DateTime<Utc>, ticks: i64) -> Vec<TelemetrySample> {
        let mut results = Vec::new();
        let now_ms = now_utc.timestamp_millis();
        if now_ms < self.tdr_backoff_until_ms {
            return results;
        }
        if !self.initialized {
            self.initialize();
        }
        if !self.initialized {
            return results;
        }

        let (Some(get_count), Some(get_handle)) = (self.get_count, self.get_handle) else {
            return results;
        };

        let mut count: c_uint = 0;
        let rc = unsafe { get_count(&mut count) };
        if is_tdr(rc) {
            self.trigger_tdr_backoff(now_ms);
            return results;
        }
        if rc != NVML_SUCCESS || count == 0 {
            return results;
        }

        let now_iso = format_utc_rfc3339(now_utc);
        for idx in 0..count {
            let mut dev: *mut c_void = std::ptr::null_mut();
            let hrc = unsafe { get_handle(idx, &mut dev) };
            if is_tdr(hrc) {
                self.trigger_tdr_backoff(now_ms);
                break;
            }
            if hrc != NVML_SUCCESS || dev.is_null() {
                continue;
            }
            if let Some(sample) = self.poll_device(idx, dev, now_utc, &now_iso, ticks) {
                results.push(sample);
            }
        }
        results
    }

    fn poll_device(
        &mut self,
        idx: c_uint,
        dev: *mut c_void,
        now_utc: DateTime<Utc>,
        now_iso: &str,
        ticks: i64,
    ) -> Option<TelemetrySample> {
        let gpu_name = self.read_name(dev).unwrap_or_else(|| format!("NVIDIA GPU {idx}"));
        let mut device_id = format!("gpu:nvidia:{idx}");
        let mut metrics: HashMap<String, f64> = HashMap::new();

        if let Some(get_pci) = self.get_pci {
            let mut pci: NvmlPciInfo = unsafe { std::mem::zeroed() };
            if unsafe { get_pci(dev, &mut pci) } == NVML_SUCCESS {
                let pci_dev = (pci.pci_device_id >> 16) & 0xFFFF;
                device_id = format!("gpu:nvidia:10de_{pci_dev:04x}:{idx}");
                metrics.insert("pci_bus".into(), pci.bus as f64);
                metrics.insert("pci_device".into(), pci.device as f64);
            }
        }

        let mut util_gpu: Option<f64> = None;
        let mut util_mem: Option<f64> = None;
        if let Some(f) = self.get_util {
            let mut u = NvmlUtilization::default();
            if unsafe { f(dev, &mut u) } == NVML_SUCCESS {
                util_gpu = Some(u.gpu as f64);
                util_mem = Some(u.memory as f64);
                metrics.insert("gpu_utilization_pct".into(), u.gpu as f64);
                metrics.insert("memory_utilization_pct".into(), u.memory as f64);
            }
        }

        let mut core_clk: Option<f64> = None;
        let mut max_clk: Option<f64> = None;
        if let Some(f) = self.get_clock {
            let mut mhz: c_uint = 0;
            if unsafe { f(dev, NVML_CLOCK_GRAPHICS, &mut mhz) } == NVML_SUCCESS {
                core_clk = Some(mhz as f64);
                metrics.insert("core_clock_mhz".into(), mhz as f64);
            }
            let mut mmhz: c_uint = 0;
            if unsafe { f(dev, NVML_CLOCK_MEM, &mut mmhz) } == NVML_SUCCESS {
                metrics.insert("memory_clock_mhz".into(), mmhz as f64);
            }
        }
        if let Some(f) = self.get_max_clock {
            let mut mhz: c_uint = 0;
            if unsafe { f(dev, NVML_CLOCK_GRAPHICS, &mut mhz) } == NVML_SUCCESS && mhz > 0 {
                max_clk = Some(mhz as f64);
                metrics.insert("max_boost_clock_mhz".into(), mhz as f64);
            }
        }
        let clock_ratio = match (core_clk, max_clk) {
            (Some(c), Some(m)) if m > 0.0 => (c / m).clamp(0.0, 1.0),
            _ => 0.25,
        };
        metrics.insert("clock_ratio".into(), clock_ratio);

        if let Some(f) = self.get_temp {
            let mut t: c_uint = 0;
            if unsafe { f(dev, NVML_TEMP_GPU, &mut t) } == NVML_SUCCESS {
                metrics.insert("temperature_c".into(), t as f64);
            }
        }
        if let Some(f) = self.get_fan {
            let mut fan: c_uint = 0;
            if unsafe { f(dev, &mut fan) } == NVML_SUCCESS {
                metrics.insert("fan_speed_pct".into(), fan as f64);
            }
        }

        let mut limit_w: Option<f64> = None;
        if let Some(f) = self.get_enforced_limit {
            let mut mw: c_uint = 0;
            if unsafe { f(dev, &mut mw) } == NVML_SUCCESS && mw > 0 {
                limit_w = Some(mw as f64 / 1000.0);
            }
        }
        if limit_w.is_none() {
            if let Some(f) = self.get_mgmt_limit {
                let mut mw: c_uint = 0;
                if unsafe { f(dev, &mut mw) } == NVML_SUCCESS && mw > 0 {
                    limit_w = Some(mw as f64 / 1000.0);
                }
            }
        }
        if let Some(lw) = limit_w {
            metrics.insert("enforced_power_limit_watts".into(), lw);
        }

        // 1. Direct nvmlDeviceGetPowerUsage
        let mut power_mw: c_uint = 0;
        let power_rc = self
            .get_power
            .map(|f| unsafe { f(dev, &mut power_mw) })
            .unwrap_or(NVML_ERROR_NOT_SUPPORTED);

        if power_rc == NVML_SUCCESS {
            let watts = power_mw as f64 / 1000.0;
            metrics.insert("nvml_power_supported".into(), 1.0);
            return Some(TelemetrySample {
                device_id: device_id.clone(),
                component_id: device_id.clone(),
                sensor_id: format!("{device_id}:nvml:board_power"),
                sensor_name: format!("{gpu_name} (GPU Board)"),
                provider: "NvmlGpuProvider".into(),
                category: category::GPU_BOARD,
                timestamp_utc: now_iso.to_string(),
                monotonic_ticks: ticks,
                power_watts: Some(watts),
                apparent_power_va: None,
                power_factor: None,
                voltage_volts: None,
                current_amps: None,
                cumulative_energy_wh: None,
                measurement_scope: scope::GPU_BOARD,
                measurement_type: measurement_type::HARDWARE_REPORTED,
                confidence: ConfidenceInfo::high(3.0, "NVIDIA NVML direct board power shunt telemetry"),
                sample_age: "00:00:00".into(),
                status: sensor_status::OK,
                calibration_version: "uncalibrated-v1".into(),
                diagnostic_detail: Some("nvmlDeviceGetPowerUsage returned direct hardware board power".into()),
                extra_metrics: Some(metrics),
            });
        }

        if is_tdr(power_rc) {
            self.trigger_tdr_backoff(now_utc.timestamp_millis());
            return None;
        }

        // 2. Fallback: nvmlDeviceGetSamples(NVML_TOTAL_POWER_SAMPLES) — works on GTX 1050 Ti!
        metrics.insert("nvml_power_supported".into(), 0.0);
        let p_limit = limit_w.unwrap_or(75.0);
        let p_idle = if p_limit <= 80.0 {
            6.5
        } else {
            (p_limit * 0.09).clamp(4.0, 20.0)
        };

        if let Some(sampled_w) = self.query_total_power_samples(dev, now_utc, p_idle, p_limit) {
            metrics.insert("nvml_power_samples_supported".into(), 1.0);
            metrics.insert("idle_baseline_watts".into(), p_idle);
            return Some(TelemetrySample {
                device_id: device_id.clone(),
                component_id: device_id.clone(),
                sensor_id: format!("{device_id}:nvml:board_power"),
                sensor_name: format!("{gpu_name} (GPU Board)"),
                provider: "NvmlGpuProvider".into(),
                category: category::GPU_BOARD,
                timestamp_utc: now_iso.to_string(),
                monotonic_ticks: ticks,
                power_watts: Some(round_n(sampled_w, 2)),
                apparent_power_va: None,
                power_factor: None,
                voltage_volts: None,
                current_amps: None,
                cumulative_energy_wh: None,
                measurement_scope: scope::GPU_BOARD,
                measurement_type: measurement_type::HARDWARE_REPORTED,
                confidence: ConfidenceInfo::high(5.0, "NVIDIA NVML nvmlDeviceGetSamples total power telemetry"),
                sample_age: "00:00:00".into(),
                status: sensor_status::OK,
                calibration_version: "uncalibrated-v1".into(),
                diagnostic_detail: Some(format!(
                    "nvmlDeviceGetSamples(NVML_TOTAL_POWER_SAMPLES) returned fresh hardware sample ({sampled_w:.2} W)"
                )),
                extra_metrics: Some(metrics),
            });
        }

        // 3. Refined bounded voltage-frequency u_eff estimation (never raw TDP)
        metrics.insert("nvml_power_samples_supported".into(), 0.0);
        if let (Some(lw), Some(ugpu)) = (limit_w, util_gpu) {
            let u_g = (ugpu / 100.0).clamp(0.0, 1.0);
            let u_m = util_mem.map(|v| (v / 100.0).clamp(0.0, 1.0)).unwrap_or(0.0);
            let r_clk = clock_ratio.clamp(0.0, 1.0);
            let u_eff = (0.70 * u_g + 0.15 * u_m + 0.15 * r_clk * r_clk * (u_g + 0.20).max(0.25))
                .clamp(0.0, 1.0);
            let p_est = (p_idle + (lw - p_idle) * u_eff.powf(0.92)).clamp(p_idle, lw);

            metrics.insert("idle_baseline_watts".into(), p_idle);
            metrics.insert("effective_utilization".into(), round_n(u_eff, 4));
            metrics.insert("estimated_board_watts".into(), round_n(p_est, 2));

            return Some(TelemetrySample {
                device_id: device_id.clone(),
                component_id: device_id.clone(),
                sensor_id: format!("{device_id}:nvml:board_power"),
                sensor_name: format!("{gpu_name} (GPU Board Estimated)"),
                provider: "NvmlGpuProvider".into(),
                category: category::GPU_BOARD,
                timestamp_utc: now_iso.to_string(),
                monotonic_ticks: ticks,
                power_watts: Some(round_n(p_est, 2)),
                apparent_power_va: None,
                power_factor: None,
                voltage_volts: None,
                current_amps: None,
                cumulative_energy_wh: None,
                measurement_scope: scope::GPU_BOARD,
                measurement_type: measurement_type::ESTIMATED,
                confidence: ConfidenceInfo::medium(
                    20.0,
                    format!(
                        "NVML shunt & samples unsupported; refined voltage-frequency u_eff={u_eff:.2} bounded model [P_idle={p_idle:.1}W..Limit={lw:.1}W]"
                    ),
                ),
                sample_age: "00:00:00".into(),
                status: sensor_status::OK,
                calibration_version: "uncalibrated-v1".into(),
                diagnostic_detail: Some(format!(
                    "NVML_ERROR_NOT_SUPPORTED on shunt & samples; refined u_eff model (P_est={p_est:.2} W)"
                )),
                extra_metrics: Some(metrics),
            });
        }

        None
    }

    fn query_total_power_samples(
        &mut self,
        dev: *mut c_void,
        now_utc: DateTime<Utc>,
        p_idle: f64,
        p_limit: f64,
    ) -> Option<f64> {
        let get_samples = self.get_samples?;
        let key = dev as usize;
        let last_seen = *self.last_sample_ts.get(&key).unwrap_or(&0);
        let mut val_type: c_int = 0;
        let mut count: c_uint = 0;

        let rc = unsafe {
            get_samples(
                dev,
                NVML_TOTAL_POWER_SAMPLES,
                last_seen,
                &mut val_type,
                &mut count,
                std::ptr::null_mut(),
            )
        };
        if rc != NVML_SUCCESS || count == 0 {
            return None;
        }

        let alloc = (count as usize).min(256);
        let mut buf = vec![
            NvmlSample {
                time_stamp: 0,
                sample_value: NvmlValue { ull_val: 0 },
            };
            alloc
        ];
        let mut req = alloc as c_uint;
        let rc2 = unsafe {
            get_samples(
                dev,
                NVML_TOTAL_POWER_SAMPLES,
                last_seen,
                &mut val_type,
                &mut req,
                buf.as_mut_ptr(),
            )
        };
        if rc2 != NVML_SUCCESS || req == 0 {
            return None;
        }

        let actual = (req as usize).min(alloc);
        let now_us = (now_utc.timestamp_millis().max(0) as u64) * 1000;
        let mut best_ts = 0u64;
        let mut best_w = 0.0f64;
        let mut found = false;

        for s in &buf[..actual] {
            if s.time_stamp == 0 {
                continue;
            }
            let mw = unsafe {
                match val_type {
                    NVML_VALUE_TYPE_DOUBLE => s.sample_value.d_val,
                    NVML_VALUE_TYPE_UNSIGNED_INT => s.sample_value.ui_val as f64,
                    NVML_VALUE_TYPE_UNSIGNED_LONG => s.sample_value.ul_val as f64,
                    NVML_VALUE_TYPE_UNSIGNED_LONG_LONG => s.sample_value.ull_val as f64,
                    NVML_VALUE_TYPE_SIGNED_LONG_LONG => s.sample_value.sll_val as f64,
                    _ => f64::NAN,
                }
            };
            if !mw.is_finite() || mw <= 0.0 {
                continue;
            }
            let w = mw / 1000.0;
            if w < p_idle || w > p_limit {
                continue;
            }
            let diff = now_us.abs_diff(s.time_stamp);
            if diff > FRESHNESS_WINDOW_US {
                continue;
            }
            if !found || s.time_stamp >= best_ts {
                best_ts = s.time_stamp;
                best_w = w;
                found = true;
            }
        }

        if found {
            self.last_sample_ts.insert(key, best_ts);
            Some(best_w)
        } else {
            None
        }
    }

    fn read_name(&self, dev: *mut c_void) -> Option<String> {
        let f = self.get_name?;
        let mut buf = [0u8; 96];
        if unsafe { f(dev, buf.as_mut_ptr() as *mut c_char, buf.len() as c_uint) } == NVML_SUCCESS {
            let end = buf.iter().position(|&b| b == 0).unwrap_or(buf.len());
            let s = String::from_utf8_lossy(&buf[..end]).trim().to_string();
            if !s.is_empty() {
                return Some(s);
            }
        }
        None
    }

    fn trigger_tdr_backoff(&mut self, now_ms: i64) {
        self.shutdown_nvml();
        self.tdr_failures = self.tdr_failures.saturating_add(1);
        let delay_sec = (2u64 << self.tdr_failures.min(5)).min(60) as i64;
        self.tdr_backoff_until_ms = now_ms + delay_sec * 1000;
    }

    fn shutdown_nvml(&mut self) {
        if self.initialized {
            if let Some(sd) = self.shutdown {
                unsafe {
                    sd();
                }
            }
            self.initialized = false;
        }
        self.last_sample_ts.clear();
    }
}

impl Drop for NvmlGpuProvider {
    fn drop(&mut self) {
        self.shutdown_nvml();
        if !self.module.is_null() {
            unsafe {
                FreeLibrary(self.module);
            }
            self.module = std::ptr::null_mut();
        }
    }
}

fn is_tdr(rc: c_int) -> bool {
    rc == NVML_ERROR_GPU_IS_LOST || rc == NVML_ERROR_RESET_REQUIRED
}

fn load_nvml_dll() -> HMODULE {
    unsafe {
        let primary = to_wide_null("nvml.dll");
        let h = LoadLibraryW(primary.as_ptr());
        if !h.is_null() {
            return h;
        }
        let fallback = to_wide_null(r"C:\Program Files\NVIDIA Corporation\NVSMI\nvml.dll");
        LoadLibraryW(fallback.as_ptr())
    }
}

unsafe fn load_sym<T: Copy>(module: HMODULE, name: &[u8]) -> Option<T> {
    let p = GetProcAddress(module, name.as_ptr());
    p.map(|f| std::mem::transmute_copy(&f))
}
