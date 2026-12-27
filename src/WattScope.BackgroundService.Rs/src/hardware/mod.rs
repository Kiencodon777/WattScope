pub mod emi;
pub mod inventory;
pub mod monitors;
pub mod nvml;
pub mod process_profiler;

use crate::models::{
    availability, measurement_type, sensor_status, SensorCapabilityEntry, TelemetrySample,
};
use chrono::{DateTime, Utc};
use windows_sys::Win32::System::Performance::{QueryPerformanceCounter, QueryPerformanceFrequency};

pub fn qpc_now() -> i64 {
    let mut t: i64 = 0;
    unsafe {
        QueryPerformanceCounter(&mut t);
    }
    t
}

pub fn qpc_frequency() -> i64 {
    let mut f: i64 = 10_000_000;
    unsafe {
        QueryPerformanceFrequency(&mut f);
    }
    f.max(1)
}

pub struct CompositeHardwareProvider {
    pub emi: emi::WindowsEnergyMeterProvider,
    pub nvml: nvml::NvmlGpuProvider,
    pub monitors: monitors::DdcCiMonitorProvider,
    pub inventory: inventory::NativeInventoryProvider,
}

impl CompositeHardwareProvider {
    pub fn new() -> Self {
        let mut emi = emi::WindowsEnergyMeterProvider::new();
        emi.initialize();
        let mut nvml = nvml::NvmlGpuProvider::new();
        nvml.initialize();
        let mut monitors = monitors::DdcCiMonitorProvider::new();
        monitors.initialize();
        let mut inventory = inventory::NativeInventoryProvider::new();
        inventory.initialize();
        Self {
            emi,
            nvml,
            monitors,
            inventory,
        }
    }

    pub fn provider_names(&self) -> Vec<String> {
        vec![
            "WindowsEnergyMeter".into(),
            "NvmlGpuProvider".into(),
            "DdcCiMonitorProvider".into(),
            "NativeInventoryProvider".into(),
        ]
    }

    pub fn refresh_topology(&mut self) {
        self.emi.initialize();
        self.nvml.refresh_topology();
        self.monitors.initialize();
        self.inventory.initialize();
    }

    pub fn poll(&mut self, now_utc: DateTime<Utc>, ticks: i64) -> Vec<TelemetrySample> {
        let mut out = Vec::with_capacity(24);
        let (emi_samples, cpu_util, disk_busy) = self.emi.poll(now_utc, ticks);
        out.extend(emi_samples);
        out.extend(self.nvml.poll(now_utc, ticks));
        out.extend(self.monitors.poll(now_utc, ticks));
        out.extend(self.inventory.poll(now_utc, ticks, cpu_util, &disk_busy));
        out
    }
}

pub fn build_capabilities(samples: &[TelemetrySample]) -> Vec<SensorCapabilityEntry> {
    samples
        .iter()
        .map(|s| {
            let avail = match s.status {
                sensor_status::OK => {
                    if s.measurement_type == measurement_type::ESTIMATED {
                        availability::ESTIMATED_ONLY
                    } else {
                        availability::AVAILABLE
                    }
                }
                sensor_status::SLEEPING => availability::SLEEPING,
                sensor_status::REQUIRES_ADMIN => availability::REQUIRES_ADMIN,
                sensor_status::UNSUPPORTED => availability::UNSUPPORTED,
                _ => availability::ERROR,
            };
            SensorCapabilityEntry {
                provider_name: s.provider.clone(),
                device_id: s.device_id.clone(),
                component_name: s.sensor_name.clone(),
                category: s.category,
                scope: s.measurement_scope,
                availability: avail,
                diagnostic_detail: s
                    .diagnostic_detail
                    .clone()
                    .unwrap_or_else(|| s.provider.clone()),
            }
        })
        .collect()
}
