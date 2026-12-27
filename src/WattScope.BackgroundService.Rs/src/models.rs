#![allow(dead_code)]

use chrono::{DateTime, NaiveDate, Utc};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::HashMap;

pub const TELEMETRY_PIPE_NAME: &str = "WattScope.Telemetry.v1";
pub const BACKGROUND_HOST_MUTEX_NAME: &str = r"Global\WattScope.BackgroundHost.Mutex";
pub const WINDOWS_SERVICE_NAME: &str = "WattScopeService";
pub const MAX_SERVER_INSTANCES: usize = 4;
pub const SERVICE_VERSION: &str = "2.2.0";
pub const DECISION_2892_VERSION_ID: &str = "EVN-2892-QD-BCT-2026-11-01";
pub const VIETNAM_UTC_OFFSET_SECS: i64 = 7 * 3600;
pub const VIETNAM_UTC_OFFSET_MS: i64 = 7 * 3600 * 1000;

pub const OFFICIAL_TARIFF_URLS: &[&str] = &[
    "https://baochinhphu.vn/chi-tiet-bieu-gia-ban-le-dien-moi-ap-dung-tu-ngay-1-11-2026-102261104104434646.htm",
    "https://www.evn.com.vn/vi-VN/news-l/Gia-dien-60-28",
    "https://cskh.evnspc.vn/TraCuu/ThongTinGiaDien",
    "https://www.evn.com.vn/d6/news/Bieu-gia-ban-le-dien-sinh-hoat-0-169-2905.aspx",
    "https://cskh.evnspc.vn/",
];

// ---- Enum integer constants matching WattScope.Core.Enums.DomainEnums ----

pub mod category {
    pub const CPU_PACKAGE: i32 = 0;
    pub const CPU_CORE: i32 = 1;
    pub const CPU_UNCORE: i32 = 2;
    pub const CPU_IGPU: i32 = 3;
    pub const CPU_DRAM: i32 = 4;
    pub const RAM: i32 = 5;
    pub const GPU_BOARD: i32 = 6;
    pub const GPU_CORE: i32 = 7;
    pub const GPU_VRAM: i32 = 8;
    pub const GPU_FAN: i32 = 9;
    pub const MOTHERBOARD: i32 = 10;
    pub const VRM: i32 = 11;
    pub const PCIE_DEVICE: i32 = 12;
    pub const STORAGE_NVME: i32 = 13;
    pub const STORAGE_SATA_SSD: i32 = 14;
    pub const STORAGE_HDD: i32 = 15;
    pub const STORAGE_EXTERNAL: i32 = 16;
    pub const COOLING_FAN: i32 = 17;
    pub const COOLING_PUMP: i32 = 18;
    pub const MONITOR: i32 = 19;
    pub const PERIPHERAL_INTERNAL: i32 = 20;
    pub const PERIPHERAL_EXTERNAL: i32 = 21;
    pub const PSU: i32 = 22;
    pub const SMART_METER: i32 = 23;
    pub const UPS: i32 = 24;
    pub const EXTERNAL_DEVICE: i32 = 25;
    pub const SYSTEM_TOTAL: i32 = 26;
}

pub mod scope {
    pub const COMPONENT: i32 = 0;
    pub const CPU_PACKAGE: i32 = 1;
    pub const CPU_CORE: i32 = 2;
    pub const CPU_UNCORE: i32 = 3;
    pub const CPU_DRAM: i32 = 4;
    pub const GPU_BOARD: i32 = 5;
    pub const GPU_CORE: i32 = 6;
    pub const GPU_VRAM: i32 = 7;
    pub const GPU_FAN: i32 = 8;
    pub const SYSTEM_DC: i32 = 9;
    pub const PC_AC: i32 = 10;
    pub const WHOLE_SETUP_AC: i32 = 11;
    pub const MONITOR_AC: i32 = 12;
    pub const EXTERNAL_DEVICE_AC: i32 = 13;
}

pub mod measurement_type {
    pub const EXTERNAL_MEASURED: i32 = 0;
    pub const HARDWARE_REPORTED: i32 = 1;
    pub const ESTIMATED: i32 = 2;
    pub const USER_CONFIGURED: i32 = 3;
    pub const UNAVAILABLE: i32 = 4;
}

pub mod confidence_level {
    pub const NONE: i32 = 0;
    pub const LOW: i32 = 1;
    pub const MEDIUM: i32 = 2;
    pub const HIGH: i32 = 3;
}

pub mod sensor_status {
    pub const OK: i32 = 0;
    pub const STALE: i32 = 1;
    pub const DISCONNECTED: i32 = 2;
    pub const SLEEPING: i32 = 3;
    pub const REQUIRES_ADMIN: i32 = 4;
    pub const UNSUPPORTED: i32 = 5;
    pub const FAULTED: i32 = 6;
}

pub mod availability {
    pub const AVAILABLE: i32 = 0;
    pub const ESTIMATED_ONLY: i32 = 1;
    pub const REQUIRES_ADMIN: i32 = 2;
    pub const SLEEPING: i32 = 3;
    pub const UNSUPPORTED: i32 = 4;
    pub const ERROR: i32 = 5;
}

pub mod operating_mode {
    pub const SOFTWARE_ESTIMATION: i32 = 0;
    pub const HARDWARE_MEASUREMENT: i32 = 1;
    pub const HYBRID_CALIBRATION: i32 = 2;
}

pub mod psu_tier {
    pub const UNCERTIFIED: i32 = 0;
    pub const STANDARD_80PLUS: i32 = 1;
    pub const BRONZE_80PLUS: i32 = 2;
    pub const SILVER_80PLUS: i32 = 3;
    pub const GOLD_80PLUS: i32 = 4;
    pub const PLATINUM_80PLUS: i32 = 5;
    pub const TITANIUM_80PLUS: i32 = 6;
    pub const DIRECT_TELEMETRY: i32 = 7;
    pub const CALIBRATED: i32 = 8;
}

pub mod sampling_policy {
    pub const MS_500: i32 = 0;
    pub const SEC_1: i32 = 1;
    pub const SEC_2: i32 = 2;
    pub const SEC_5: i32 = 3;
    pub const ADAPTIVE: i32 = 4;
    pub const LOW_POWER: i32 = 5;

    pub fn interval_ms(policy: i32, is_idle: bool) -> u64 {
        match policy {
            MS_500 => 500,
            SEC_1 => 1000,
            SEC_2 => 2000,
            SEC_5 => 5000,
            ADAPTIVE => if is_idle { 3000 } else { 1000 },
            LOW_POWER => 5000,
            _ => 1000,
        }
    }

    pub fn max_gap_seconds(policy: i32) -> f64 {
        match policy {
            MS_500 => 10.0,
            SEC_1 => 15.0,
            SEC_2 => 20.0,
            SEC_5 => 30.0,
            ADAPTIVE => 25.0,
            LOW_POWER => 30.0,
            _ => 15.0,
        }
    }
}

pub mod integration_method {
    pub const TRAPEZOIDAL: i32 = 0;
    pub const HARDWARE_COUNTER: i32 = 1;
    pub const COUNTER_WRAPPED: i32 = 2;
    pub const GAP_SKIPPED: i32 = 3;
}

pub mod gap_reason {
    pub const SLEEP_OR_HIBERNATE: i32 = 0;
    pub const SHUTDOWN_OR_RESTART: i32 = 1;
    pub const CRASH_OR_POWER_LOSS: i32 = 2;
    pub const SENSOR_DISCONNECTED: i32 = 3;
    pub const SMART_METER_OFFLINE: i32 = 4;
    pub const MONITORING_PAUSED: i32 = 5;
}

pub mod tariff_source_kind {
    pub const EMBEDDED_REFERENCE_SEED: i32 = 0;
    pub const OFFICIAL_WEB_VERIFIED: i32 = 1;
    pub const USER_CUSTOM_MANIFEST: i32 = 2;
    pub const FIXED_RATE: i32 = 3;
    pub const AVERAGE_REFERENCE_RATE: i32 = 4;
}

pub mod tariff_update_status {
    pub const UPDATED: i32 = 0;
    pub const ALREADY_UP_TO_DATE: i32 = 1;
    pub const UNVERIFIED_REJECTED: i32 = 2;
    pub const OFFLINE_CACHED_FALLBACK: i32 = 3;
    pub const FAILED: i32 = 4;
}

pub mod billing_mode {
    pub const EVN_PROGRESSIVE: i32 = 0;
    pub const FIXED_RATE: i32 = 1;
    pub const AVERAGE_REFERENCE: i32 = 2;
    pub const HOUSEHOLD_INCREMENTAL: i32 = 3;
}

pub mod smart_meter_provider {
    pub const MQTT_GENERIC: i32 = 0;
    pub const HOME_ASSISTANT: i32 = 1;
    pub const SHELLY_GEN2: i32 = 2;
    pub const TAPO: i32 = 3;
    pub const ESP_HOME: i32 = 4;
    pub const USB_HID_UPS: i32 = 5;
    pub const DIGITAL_PSU: i32 = 6;
}

pub mod smart_meter_scope {
    pub const WHOLE_SETUP_AC: i32 = 0;
    pub const PC_AC_ONLY: i32 = 1;
}

pub mod power_state {
    pub const UNKNOWN: i32 = 0;
    pub const IDLE: i32 = 1;
    pub const BROWSING_OR_OFFICE: i32 = 2;
    pub const GAMING_OR_3D: i32 = 3;
    pub const RENDERING_OR_COMPUTE: i32 = 4;
    pub const SLEEP_OR_STANDBY: i32 = 5;
}

pub mod timeline_resolution {
    pub const RAW: i32 = 0;
    pub const MINUTE: i32 = 1;
    pub const HOUR: i32 = 2;
    pub const DAY: i32 = 3;
}

// ---- Core Telemetry & Breakdown Models ----

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ConfidenceInfo {
    pub score: f64,
    pub level: i32,
    pub error_margin_percent: f64,
    pub assumptions: String,
}

impl ConfidenceInfo {
    pub fn none(reason: impl Into<String>) -> Self {
        Self {
            score: 0.0,
            level: confidence_level::NONE,
            error_margin_percent: 100.0,
            assumptions: reason.into(),
        }
    }

    pub fn high(error_margin_percent: f64, assumptions: impl Into<String>) -> Self {
        Self {
            score: 0.95,
            level: confidence_level::HIGH,
            error_margin_percent,
            assumptions: assumptions.into(),
        }
    }

    pub fn medium(error_margin_percent: f64, assumptions: impl Into<String>) -> Self {
        Self {
            score: 0.70,
            level: confidence_level::MEDIUM,
            error_margin_percent,
            assumptions: assumptions.into(),
        }
    }

    pub fn low(error_margin_percent: f64, assumptions: impl Into<String>) -> Self {
        Self {
            score: 0.45,
            level: confidence_level::LOW,
            error_margin_percent,
            assumptions: assumptions.into(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TelemetrySample {
    pub device_id: String,
    pub component_id: String,
    pub sensor_id: String,
    pub sensor_name: String,
    pub provider: String,
    pub category: i32,
    pub timestamp_utc: String,
    pub monotonic_ticks: i64,
    pub power_watts: Option<f64>,
    pub apparent_power_va: Option<f64>,
    pub power_factor: Option<f64>,
    pub voltage_volts: Option<f64>,
    pub current_amps: Option<f64>,
    pub cumulative_energy_wh: Option<f64>,
    pub measurement_scope: i32,
    pub measurement_type: i32,
    pub confidence: ConfidenceInfo,
    pub sample_age: String,
    pub status: i32,
    pub calibration_version: String,
    pub diagnostic_detail: Option<String>,
    pub extra_metrics: Option<HashMap<String, f64>>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SensorCapabilityEntry {
    pub provider_name: String,
    pub device_id: String,
    pub component_name: String,
    pub category: i32,
    pub scope: i32,
    pub availability: i32,
    pub diagnostic_detail: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PowerBreakdown {
    pub timestamp_utc: String,
    pub monotonic_ticks: i64,
    pub p_dc_watts: f64,
    pub p_pc_ac_watts: f64,
    pub p_psu_loss_watts: f64,
    pub p_monitors_watts: f64,
    pub p_external_watts: f64,
    pub p_total_watts: f64,
    pub psu_efficiency: f64,
    pub psu_load_fraction: f64,
    pub operating_mode: i32,
    pub deduplication_notes: Vec<String>,
    pub excluded_sensor_ids: Vec<String>,
    pub component_samples: Vec<TelemetrySample>,
    pub overall_measurement_type: i32,
    pub overall_confidence: ConfidenceInfo,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EnergyGapRecord {
    pub id: String,
    pub start_utc: String,
    pub end_utc: String,
    pub reason: i32,
    pub unmeasured_estimate_flag: bool,
    pub note: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EnergyDeltaResult {
    pub delta_kwh: f64,
    pub delta_time_seconds: f64,
    pub integration_method: i32,
    pub gap_record: Option<EnergyGapRecord>,
    pub counter_reset_detected: bool,
}

// ---- Tariff & Billing Models ----

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TariffTier {
    pub tier_number: i32,
    pub from_kwh_inclusive: f64,
    pub to_kwh_exclusive: Option<f64>,
    pub unit_price_ex_vat_vnd: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TariffSchedule {
    pub version_id: String,
    pub source_kind: i32,
    pub verified_from_official_web: bool,
    pub effective_from_utc: String,
    pub vat_rate: f64,
    pub tiers: Vec<TariffTier>,
    pub average_reference_rate_vnd: Option<f64>,
    pub source_url: String,
    pub content_sha256: String,
    pub fetched_utc: String,
    pub decision_title: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TariffUpdateOutcome {
    pub status: i32,
    pub schedule: Option<TariffSchedule>,
    pub source_url: String,
    pub message: String,
    pub checked_utc: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TierCostLine {
    pub tier_number: i32,
    pub from_kwh_inclusive: f64,
    pub to_kwh_exclusive: Option<f64>,
    pub kwh_in_tier: f64,
    pub unit_price_ex_vat_vnd: f64,
    pub cost_ex_vat_vnd: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DailyCostAttribution {
    pub date: String,
    pub pc_energy_kwh: f64,
    pub cost_ex_vat_vnd: f64,
    pub vat_vnd: f64,
    pub cost_inc_vat_vnd: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BillingResult {
    pub cycle_start_date: String,
    pub cycle_end_date: String,
    pub total_pc_energy_kwh: f64,
    pub base_household_energy_kwh: f64,
    pub total_cost_ex_vat_vnd: f64,
    pub vat_vnd: f64,
    pub total_cost_inc_vat_vnd: f64,
    pub tier_breakdown: Vec<TierCostLine>,
    pub daily_attributions: Vec<DailyCostAttribution>,
    pub calculation_mode: i32,
    pub tariff_version_id: String,
}

// ---- Analytics, App Energy, Timeline & IPC Models ----

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RollupBucket {
    pub bucket_start_utc: String,
    pub avg_watts: f64,
    pub min_watts: f64,
    pub max_watts: f64,
    pub energy_wh: f64,
    pub cost_vnd: f64,
    pub tariff_version_id: String,
    pub sample_count: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppEnergySample {
    pub timestamp_utc: String,
    pub process_name: String,
    pub pid: i32,
    pub cpu_percent: f64,
    pub gpu_percent: f64,
    pub disk_bytes_per_sec: f64,
    pub memory_mb: f64,
    pub attributed_watts: f64,
    pub energy_wh: f64,
}

#[derive(Debug, Clone)]
pub struct AppAttributionResult {
    pub timestamp_utc: String,
    pub total_pc_ac_watts: f64,
    pub apps: Vec<AppEnergySample>,
    pub system_background_watts: f64,
    pub unallocated_watts: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TimelineQuery {
    #[serde(alias = "FromUtc")]
    pub from_utc: String,
    #[serde(alias = "ToUtc")]
    pub to_utc: String,
    #[serde(alias = "Resolution")]
    pub resolution: i32,
    #[serde(default = "default_max_points", alias = "MaxPoints")]
    pub max_points: i32,
}

fn default_max_points() -> i32 {
    2000
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TimelineSeriesResult {
    pub buckets: Vec<RollupBucket>,
    pub gaps: Vec<EnergyGapRecord>,
    pub total_energy_kwh: f64,
    pub avg_watts: f64,
    pub peak_watts: f64,
    pub estimated_cost_vnd: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DatabaseIntegrityReport {
    pub passed: bool,
    pub detail: String,
    pub checked_utc: String,
    pub backup_restored_path: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ServiceStatusDto {
    pub mode: String,
    pub is_elevated: bool,
    pub database_path: String,
    pub uptime_seconds: f64,
    pub active_sample_interval_ms: i32,
    pub last_sample_utc: Option<String>,
    pub db_size_bytes: i64,
    pub active_providers: Vec<String>,
    pub is_monitoring_paused: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LiveSnapshotDto {
    pub breakdown: PowerBreakdown,
    pub last_energy_delta: Option<EnergyDeltaResult>,
    pub today_energy_kwh: f64,
    pub today_cost_vnd: f64,
    pub month_energy_kwh: f64,
    pub month_cost_vnd: f64,
    pub active_power_state: i32,
    pub top_apps: Vec<AppEnergySample>,
    pub active_tariff: Option<TariffSchedule>,
    pub sampling_policy: i32,
    pub is_elevated: bool,
    pub collector_mode: String,
    pub service_version: String,
    pub capabilities: Vec<SensorCapabilityEntry>,
    pub warnings: Vec<String>,
    pub service_status: Option<ServiceStatusDto>,
    pub is_monitoring_paused: bool,
    pub today_avg_watts: f64,
    pub today_peak_watts: f64,
    pub system_background_watts: f64,
    pub unallocated_watts: f64,
    pub valid_telemetry_hours: f64,
    pub valid_telemetry_days: i32,
    pub first_telemetry_date_in_cycle: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IpcRequest {
    #[serde(alias = "Command", default)]
    pub command: String,
    #[serde(alias = "PayloadJson", default)]
    pub payload_json: Option<String>,
    #[serde(alias = "CorrelationId", default)]
    pub correlation_id: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IpcResponse {
    pub success: bool,
    pub error: Option<String>,
    pub payload_json: Option<String>,
    pub correlation_id: String,
}

impl IpcResponse {
    pub fn ok_json<T: Serialize>(value: &T, correlation_id: String) -> Self {
        match serde_json::to_string(value) {
            Ok(payload) => Self {
                success: true,
                error: None,
                payload_json: Some(payload),
                correlation_id,
            },
            Err(e) => Self::err(format!("JSON serialization error: {e}"), correlation_id),
        }
    }

    pub fn err(msg: impl Into<String>, correlation_id: String) -> Self {
        Self {
            success: false,
            error: Some(msg.into()),
            payload_json: None,
            correlation_id,
        }
    }
}

// ---- Settings & Profiles ----

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct PsuCurvePoint {
    pub load_fraction: f64,
    pub efficiency: f64,
}

impl Default for PsuCurvePoint {
    fn default() -> Self {
        Self {
            load_fraction: 0.5,
            efficiency: 0.85,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct PsuConfig {
    pub model_name: String,
    pub rated_watts: f64,
    pub efficiency_tier: i32,
    pub is_user_configured: bool,
    pub custom_curve_points: Option<Vec<PsuCurvePoint>>,
}

impl Default for PsuConfig {
    fn default() -> Self {
        Self {
            model_name: "Generic 450W (Chưa hiệu chỉnh — giả định ~72%)".to_string(),
            rated_watts: 450.0,
            efficiency_tier: psu_tier::UNCERTIFIED,
            is_user_configured: false,
            custom_curve_points: None,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct MonitorConfig {
    pub monitor_id: String,
    pub name: String,
    pub min_watts: f64,
    pub max_watts: f64,
    pub standby_watts: f64,
    pub use_ddc_ci: bool,
    pub is_user_calibrated: bool,
}

impl Default for MonitorConfig {
    fn default() -> Self {
        Self {
            monitor_id: String::new(),
            name: String::new(),
            min_watts: 12.0,
            max_watts: 32.0,
            standby_watts: 0.5,
            use_ddc_ci: true,
            is_user_calibrated: false,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ExternalDeviceConfig {
    pub device_id: String,
    pub name: String,
    pub watts: f64,
    pub is_always_on: bool,
    pub enabled: bool,
    pub category_label: String,
}

impl Default for ExternalDeviceConfig {
    fn default() -> Self {
        Self {
            device_id: String::new(),
            name: String::new(),
            watts: 0.0,
            is_always_on: false,
            enabled: true,
            category_label: "External".to_string(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct SmartMeterConfig {
    pub enabled: bool,
    pub provider_type: i32,
    pub plug_scope: i32,
    pub endpoint: String,
    pub port: i32,
    pub topic_or_entity_id: String,
    pub username: String,
    pub use_tls: bool,
    pub allow_assumed_power_factor: bool,
    pub assumed_power_factor: f64,
    pub poll_interval_seconds: i32,
    pub secret_key: String,
}

impl Default for SmartMeterConfig {
    fn default() -> Self {
        Self {
            enabled: false,
            provider_type: smart_meter_provider::MQTT_GENERIC,
            plug_scope: smart_meter_scope::WHOLE_SETUP_AC,
            endpoint: String::new(),
            port: 1883,
            topic_or_entity_id: String::new(),
            username: String::new(),
            use_tls: true,
            allow_assumed_power_factor: true,
            assumed_power_factor: 0.90,
            poll_interval_seconds: 2,
            secret_key: "smartmeter-default".to_string(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct PowerModelConfig {
    pub operating_mode: i32,
    pub psu: PsuConfig,
    pub monitors: Vec<MonitorConfig>,
    pub external_devices: Vec<ExternalDeviceConfig>,
    pub is_mobile_form_factor: bool,
    pub non_gpu_pcie_count: i32,
    pub configured_aio_pump_watts: f64,
    pub allow_assumed_power_factor: bool,
    pub assumed_power_factor: f64,
    pub calibration_version: String,
}

impl Default for PowerModelConfig {
    fn default() -> Self {
        Self {
            operating_mode: operating_mode::SOFTWARE_ESTIMATION,
            psu: PsuConfig::default(),
            monitors: Vec::new(),
            external_devices: Vec::new(),
            is_mobile_form_factor: false,
            non_gpu_pcie_count: 0,
            configured_aio_pump_watts: 0.0,
            allow_assumed_power_factor: true,
            assumed_power_factor: 0.90,
            calibration_version: "uncalibrated-v1".to_string(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct CalibrationProfile {
    pub version: String,
    pub updated_utc: String,
    pub workload_scale_factors: HashMap<String, f64>,
    pub calibrated_psu_curve: Vec<PsuCurvePoint>,
    pub sample_count: i32,
    pub median_error_percent: f64,
    pub notes: String,
}

impl Default for CalibrationProfile {
    fn default() -> Self {
        Self {
            version: "uncalibrated-v1".to_string(),
            updated_utc: Utc::now().to_rfc3339(),
            workload_scale_factors: HashMap::new(),
            calibrated_psu_curve: Vec::new(),
            sample_count: 0,
            median_error_percent: 0.0,
            notes: String::new(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AlertPolicy {
    pub monthly_budget_vnd: f64,
    pub monthly_budget_kwh: f64,
    pub power_spike_watts: f64,
    pub spike_duration_seconds: i32,
    pub sensor_disconnect_grace_seconds: i32,
    pub cooldown_minutes: i32,
    pub enable_toast: bool,
    pub enable_tray_balloon: bool,
}

impl Default for AlertPolicy {
    fn default() -> Self {
        Self {
            monthly_budget_vnd: 500_000.0,
            monthly_budget_kwh: 200.0,
            power_spike_watts: 450.0,
            spike_duration_seconds: 30,
            sensor_disconnect_grace_seconds: 15,
            cooldown_minutes: 30,
            enable_toast: true,
            enable_tray_balloon: true,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AppSettings {
    pub language: String,
    pub theme: i32,
    pub reduce_motion: bool,
    pub reduce_motion_in_fullscreen_game: bool,
    pub sampling_policy: i32,
    pub auto_start_service: bool,
    pub minimize_to_tray: bool,
    pub show_mini_monitor: bool,
    pub billing_cycle_start_day: i32,
    pub base_household_monthly_kwh: f64,
    pub billing_mode: i32,
    pub fixed_rate_vnd: f64,
    pub include_vat: bool,
    pub raw_retention_days: i32,
    pub minute_retention_days: i32,
    pub hour_retention_days: i32,
    pub app_retention_days: i32,
    pub power_model: PowerModelConfig,
    pub smart_meter: SmartMeterConfig,
    pub alerts: AlertPolicy,
    pub is_advanced_mode: bool,
    pub first_run_completed: bool,
    pub close_ui_frees_memory: bool,
}

impl Default for AppSettings {
    fn default() -> Self {
        Self {
            language: "vi-VN".to_string(),
            theme: 0,
            reduce_motion: false,
            reduce_motion_in_fullscreen_game: true,
            sampling_policy: sampling_policy::SEC_1,
            auto_start_service: false,
            minimize_to_tray: true,
            show_mini_monitor: false,
            billing_cycle_start_day: 1,
            base_household_monthly_kwh: 0.0,
            billing_mode: billing_mode::EVN_PROGRESSIVE,
            fixed_rate_vnd: 3000.0,
            include_vat: true,
            raw_retention_days: 7,
            minute_retention_days: 90,
            hour_retention_days: 730,
            app_retention_days: 3,
            power_model: PowerModelConfig::default(),
            smart_meter: SmartMeterConfig::default(),
            alerts: AlertPolicy::default(),
            is_advanced_mode: false,
            first_run_completed: false,
            close_ui_frees_memory: true,
        }
    }
}

// ---- Monitor Profile Catalog ----

#[derive(Debug, Clone, Copy)]
pub struct MonitorSpec {
    pub pattern: &'static str,
    pub display_name: &'static str,
    pub min_watts: f64,
    pub max_watts: f64,
    pub standby_watts: f64,
}

pub const GENERIC_MONITOR_SPEC: MonitorSpec = MonitorSpec {
    pattern: "Generic",
    display_name: "Generic Monitor (12–32 W)",
    min_watts: 12.0,
    max_watts: 32.0,
    standby_watts: 0.5,
};

pub const KNOWN_MONITOR_PROFILES: &[MonitorSpec] = &[
    MonitorSpec { pattern: "MSI PRO MP223", display_name: "MSI PRO MP223 (21.5\" VA 100Hz)", min_watts: 8.5, max_watts: 22.0, standby_watts: 0.5 },
    MonitorSpec { pattern: "MSI MP223", display_name: "MSI MP223 (21.5\" VA 100Hz)", min_watts: 8.5, max_watts: 22.0, standby_watts: 0.5 },
    MonitorSpec { pattern: "MP223", display_name: "MSI MP223 (21.5\" VA 100Hz)", min_watts: 8.5, max_watts: 22.0, standby_watts: 0.5 },
    MonitorSpec { pattern: "MP243", display_name: "MSI MP243 (23.8\" IPS)", min_watts: 10.0, max_watts: 26.0, standby_watts: 0.5 },
    MonitorSpec { pattern: "MP273", display_name: "MSI MP273 (27\" IPS)", min_watts: 11.5, max_watts: 30.0, standby_watts: 0.5 },
];

pub fn match_monitor_profile(name: &str) -> Option<MonitorSpec> {
    let lower = name.to_ascii_lowercase();
    KNOWN_MONITOR_PROFILES
        .iter()
        .copied()
        .find(|spec| lower.contains(&spec.pattern.to_ascii_lowercase()))
}

// ---- EVN Reference Seed & Time Helpers ----

pub fn create_decision_2892_seed() -> TariffSchedule {
    let tiers = vec![
        TariffTier { tier_number: 1, from_kwh_inclusive: 0.0, to_kwh_exclusive: Some(100.0), unit_price_ex_vat_vnd: 1901.0 },
        TariffTier { tier_number: 2, from_kwh_inclusive: 100.0, to_kwh_exclusive: Some(200.0), unit_price_ex_vat_vnd: 2289.0 },
        TariffTier { tier_number: 3, from_kwh_inclusive: 200.0, to_kwh_exclusive: Some(400.0), unit_price_ex_vat_vnd: 2894.0 },
        TariffTier { tier_number: 4, from_kwh_inclusive: 400.0, to_kwh_exclusive: Some(700.0), unit_price_ex_vat_vnd: 3456.0 },
        TariffTier { tier_number: 5, from_kwh_inclusive: 700.0, to_kwh_exclusive: None, unit_price_ex_vat_vnd: 3844.0 },
    ];
    let canonical = "EVN-2892-QD-BCT-2026-11-01|0-100:1901|100-200:2289|200-400:2894|400-700:3456|700+:3844|AVG:2159.9037|VAT:0.08";
    let mut hasher = Sha256::new();
    hasher.update(canonical.as_bytes());
    let sha = format!("{:x}", hasher.finalize());

    TariffSchedule {
        version_id: DECISION_2892_VERSION_ID.to_string(),
        source_kind: tariff_source_kind::EMBEDDED_REFERENCE_SEED,
        verified_from_official_web: false,
        effective_from_utc: "2026-10-31T17:00:00+00:00".to_string(),
        vat_rate: 0.08,
        tiers,
        average_reference_rate_vnd: Some(2159.9037),
        source_url: "embedded://evn/2892-qd-bct-2026-11-01".to_string(),
        content_sha256: sha,
        fetched_utc: "2026-10-31T17:00:00+00:00".to_string(),
        decision_title: "Quyết định 2892/QĐ-BCT (Tham chiếu nội bộ — chờ xác minh trực tuyến)".to_string(),
    }
}

pub fn format_utc_rfc3339(dt: DateTime<Utc>) -> String {
    dt.to_rfc3339_opts(chrono::SecondsFormat::Micros, false)
}

pub fn parse_utc_ms(iso: &str) -> Option<i64> {
    DateTime::parse_from_rfc3339(iso)
        .ok()
        .map(|d| d.timestamp_millis())
}

pub fn unix_ms_to_rfc3339(ms: i64) -> String {
    DateTime::from_timestamp_millis(ms)
        .map(format_utc_rfc3339)
        .unwrap_or_else(|| format_utc_rfc3339(Utc::now()))
}

pub fn vietnam_date_from_utc_ms(utc_ms: i64) -> NaiveDate {
    let vn_secs = (utc_ms + VIETNAM_UTC_OFFSET_MS).div_euclid(1000);
    DateTime::from_timestamp(vn_secs, 0)
        .map(|d| d.date_naive())
        .unwrap_or_else(|| Utc::now().date_naive())
}

pub fn vietnam_date_start_utc_ms(date: NaiveDate) -> i64 {
    let dt = date.and_hms_opt(0, 0, 0).unwrap().and_utc();
    dt.timestamp_millis() - VIETNAM_UTC_OFFSET_MS
}

pub fn round_n(v: f64, decimals: i32) -> f64 {
    if !v.is_finite() {
        return 0.0;
    }
    let factor = 10f64.powi(decimals);
    (v * factor).round() / factor
}
