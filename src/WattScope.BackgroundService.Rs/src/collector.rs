use crate::billing::{calculate_cost, compute_incremental_sample_cost_vnd};
use crate::database::SqliteDatabase;
use crate::estimator::{compute_power_breakdown, EnergyIntegrator, PowerStateDetector};
use crate::hardware::process_profiler::AppEnergyProfiler;
use crate::hardware::{build_capabilities, qpc_frequency, qpc_now, CompositeHardwareProvider};
use crate::ipc::NamedPipeIpcServer;
use crate::models::*;
use crate::options::{trim_working_set, HostRuntimeOptions};
use crate::tariff::{check_evn_tariffs_live, poll_smart_meter, save_secret};
use crate::{log_err, log_info, log_warn};
use chrono::{Datelike, NaiveDate, Utc};
use std::collections::HashMap;
use std::fs;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, RwLock};
use std::thread;
use std::time::{Duration, Instant};
use uuid::Uuid;

const BATCH_FLUSH_INTERVAL: Duration = Duration::from_secs(5);
const BATCH_FLUSH_MAX_COUNT: usize = 10;
const SUMMARY_REFRESH_INTERVAL: Duration = Duration::from_secs(60);
const ROLLUP_CHECKPOINT_INTERVAL: Duration = Duration::from_secs(300);
const RETENTION_INTERVAL: Duration = Duration::from_secs(3600);
const TARIFF_CHECK_INTERVAL: Duration = Duration::from_secs(86_400);
const APP_SAMPLE_INTERVAL: Duration = Duration::from_secs(3);
const APP_PERSIST_INTERVAL: Duration = Duration::from_secs(15);
const WAL_TRUNCATE_THRESHOLD_BYTES: u64 = 12 * 1024 * 1024;

struct AppPersistAcc {
    process_name: String,
    last_ts: String,
    last_pid: i32,
    cpu_sum: f64,
    gpu_sum: f64,
    disk_sum: f64,
    mem_sum: f64,
    watts_sum: f64,
    energy_wh_sum: f64,
    count: u32,
}

impl AppPersistAcc {
    fn new(name: String) -> Self {
        Self {
            process_name: name,
            last_ts: String::new(),
            last_pid: 0,
            cpu_sum: 0.0,
            gpu_sum: 0.0,
            disk_sum: 0.0,
            mem_sum: 0.0,
            watts_sum: 0.0,
            energy_wh_sum: 0.0,
            count: 0,
        }
    }

    fn add(&mut self, s: &AppEnergySample) {
        self.last_ts = s.timestamp_utc.clone();
        self.last_pid = s.pid;
        self.cpu_sum += s.cpu_percent;
        self.gpu_sum += s.gpu_percent;
        self.disk_sum += s.disk_bytes_per_sec;
        self.mem_sum += s.memory_mb;
        self.watts_sum += s.attributed_watts;
        self.energy_wh_sum += s.energy_wh;
        self.count += 1;
    }

    fn into_sample(self) -> AppEnergySample {
        let n = self.count.max(1) as f64;
        AppEnergySample {
            timestamp_utc: self.last_ts,
            process_name: self.process_name,
            pid: self.last_pid,
            cpu_percent: self.cpu_sum / n,
            gpu_percent: self.gpu_sum / n,
            disk_bytes_per_sec: self.disk_sum / n,
            memory_mb: self.mem_sum / n,
            attributed_watts: self.watts_sum / n,
            energy_wh: self.energy_wh_sum,
        }
    }
}

struct MutablePipeline {
    settings: AppSettings,
    tariff: TariffSchedule,
    calibration: Option<CalibrationProfile>,
    integrator: EnergyIntegrator,
    power_state_detector: PowerStateDetector,
    app_profiler: AppEnergyProfiler,
    hardware: CompositeHardwareProvider,
    pending_samples: Vec<(PowerBreakdown, EnergyDeltaResult, f64, String)>,
    pending_apps: Vec<AppEnergySample>,
    app_persist_buf: HashMap<String, AppPersistAcc>,
    last_app_persist_flush: Instant,
    last_app_sample_run: Option<Instant>,
    last_smart_meter_poll: Option<Instant>,
    latest_smart_meter: Option<TelemetrySample>,
    latest_app_result: Option<AppAttributionResult>,
    today_date_vn: NaiveDate,
    today_energy_kwh: f64,
    today_cost_vnd: f64,
    today_avg_watts: f64,
    today_peak_watts: f64,
    month_energy_kwh: f64,
    month_cost_vnd: f64,
    valid_telemetry_hours: f64,
    valid_telemetry_days: i32,
    first_telemetry_date: Option<NaiveDate>,
    last_valid_sample_date_vn: Option<NaiveDate>,
    last_sample_utc: Option<String>,
    active_power_state: i32,
    paused_at_utc: Option<String>,
    integrity_warning: Option<String>,
    shutdown_flushed: bool,
}

pub struct CollectorEngine {
    options: HostRuntimeOptions,
    db: Arc<SqliteDatabase>,
    started_instant: Instant,
    stop_flag: Arc<AtomicBool>,
    is_paused: Arc<AtomicBool>,
    is_suspended: Arc<AtomicBool>,
    provider_names: Vec<String>,
    pipeline: Mutex<MutablePipeline>,
    latest_snapshot: RwLock<Option<LiveSnapshotDto>>,
    latest_status: RwLock<ServiceStatusDto>,
    latest_capabilities: RwLock<Vec<SensorCapabilityEntry>>,
    latest_top_apps: RwLock<Vec<AppEnergySample>>,
}

impl CollectorEngine {
    pub fn new(options: HostRuntimeOptions, stop_flag: Arc<AtomicBool>) -> Arc<Self> {
        let db = Arc::new(SqliteDatabase::new(
            options.database_path.clone(),
            options.backups_directory.clone(),
        ));
        let hardware = CompositeHardwareProvider::new();
        let provider_names = hardware.provider_names();
        let now_ms = Utc::now().timestamp_millis();

        let initial_status = ServiceStatusDto {
            mode: options.collector_mode_label().to_string(),
            is_elevated: options.is_elevated,
            database_path: options.database_path.to_string_lossy().into_owned(),
            uptime_seconds: 0.0,
            active_sample_interval_ms: 1000,
            last_sample_utc: None,
            db_size_bytes: 0,
            active_providers: provider_names.clone(),
            is_monitoring_paused: false,
        };

        let pipeline = MutablePipeline {
            settings: AppSettings::default(),
            tariff: create_decision_2892_seed(),
            calibration: None,
            integrator: EnergyIntegrator::new(sampling_policy::SEC_1, qpc_frequency()),
            power_state_detector: PowerStateDetector::new(3),
            app_profiler: AppEnergyProfiler::new(),
            hardware,
            pending_samples: Vec::with_capacity(16),
            pending_apps: Vec::with_capacity(32),
            app_persist_buf: HashMap::new(),
            last_app_persist_flush: Instant::now(),
            last_app_sample_run: None,
            last_smart_meter_poll: None,
            latest_smart_meter: None,
            latest_app_result: None,
            today_date_vn: vietnam_date_from_utc_ms(now_ms),
            today_energy_kwh: 0.0,
            today_cost_vnd: 0.0,
            today_avg_watts: 0.0,
            today_peak_watts: 0.0,
            month_energy_kwh: 0.0,
            month_cost_vnd: 0.0,
            valid_telemetry_hours: 0.0,
            valid_telemetry_days: 0,
            first_telemetry_date: None,
            last_valid_sample_date_vn: None,
            last_sample_utc: None,
            active_power_state: power_state::UNKNOWN,
            paused_at_utc: None,
            integrity_warning: None,
            shutdown_flushed: false,
        };

        Arc::new(Self {
            options,
            db,
            started_instant: Instant::now(),
            stop_flag,
            is_paused: Arc::new(AtomicBool::new(false)),
            is_suspended: Arc::new(AtomicBool::new(false)),
            provider_names,
            pipeline: Mutex::new(pipeline),
            latest_snapshot: RwLock::new(None),
            latest_status: RwLock::new(initial_status),
            latest_capabilities: RwLock::new(Vec::new()),
            latest_top_apps: RwLock::new(Vec::new()),
        })
    }

    pub fn on_power_suspend(&self) {
        self.is_suspended.store(true, Ordering::SeqCst);
        let mut p = self.pipeline.lock().unwrap();
        self.flush_pending_locked(&mut p, true);
        p.integrator.on_suspend(format_utc_rfc3339(Utc::now()));
        log_info!("System Suspend received: flushed DB batch and suspended EnergyIntegrator.");
    }

    pub fn on_power_resume(&self) {
        self.is_suspended.store(false, Ordering::SeqCst);
        let mut p = self.pipeline.lock().unwrap();
        let gap = p.integrator.on_resume(format_utc_rfc3339(Utc::now()));
        let _ = self.db.record_gap(&gap);
        p.hardware.refresh_topology();
        log_info!("System Resume received: recorded SleepOrHibernate gap and refreshed topology.");
    }

    pub fn run(self: Arc<Self>) {
        let had_clean_shutdown = self.consume_clean_shutdown_marker();
        log_info!(
            "Starting WattScope Rust Collector v{}. Mode={}, Elevated={}, DataDir={}, CleanShutdownPrev={}",
            SERVICE_VERSION,
            self.options.collector_mode_label(),
            self.options.is_elevated,
            self.options.data_directory.display(),
            had_clean_shutdown
        );

        // 1. Initialize SQLite DB
        match self.db.initialize() {
            Ok(rep) => {
                if !rep.passed {
                    log_warn!("SQLite startup quick_check notice: {}", rep.detail);
                    self.pipeline.lock().unwrap().integrity_warning = Some(rep.detail);
                }
            }
            Err(e) => {
                log_err!("SQLite initialization failed: {e}");
                return;
            }
        }

        // 2. Load settings, calibration, active tariff, and reconcile startup gap
        let (should_bg_tariff_check, initial_tariff) = {
            let mut p = self.pipeline.lock().unwrap();
            if let Ok(s) = self.db.load_settings() {
                p.settings = s;
            }
            if let Ok(Some(cal)) = self.db.get_active_calibration() {
                p.calibration = Some(cal);
            }
            if let Ok(Some(t)) = self.db.get_active_tariff() {
                p.tariff = t;
            }
            { let pol = p.settings.sampling_policy; p.integrator.reset(pol); }

            if let Ok(last_ms) = self.db.get_last_sample_timestamp_ms() {
                if let Some(gap) = p.integrator.reconcile_startup_gap(last_ms, Utc::now(), had_clean_shutdown) {
                    let _ = self.db.record_gap(&gap);
                    log_info!("Recorded startup gap: reason={} ({} -> {})", gap.reason, gap.start_utc, gap.end_utc);
                }
            }

            let stale_tariff = !p.tariff.verified_from_official_web
                || parse_utc_ms(&p.tariff.fetched_utc)
                    .map(|ms| (Utc::now().timestamp_millis() - ms) > 86_400_000)
                    .unwrap_or(true);
            (stale_tariff, p.tariff.clone())
        };

        // 3. Initial sample, summary refresh, flush, and WorkingSet trim
        self.run_sampling_cycle();
        self.refresh_period_summaries();
        {
            let mut p = self.pipeline.lock().unwrap();
            self.flush_pending_locked(&mut p, false);
        }

        let trim = trim_working_set();
        log_info!(
            "Post-startup WorkingSet trim: Succeeded={}, Before={:.1} MB, After={:.1} MB, Private={:.1} MB",
            trim.succeeded,
            trim.ws_before_bytes as f64 / (1024.0 * 1024.0),
            trim.ws_after_bytes as f64 / (1024.0 * 1024.0),
            trim.private_bytes as f64 / (1024.0 * 1024.0)
        );

        // 4. Start Named Pipe IPC Server
        let engine_for_ipc = Arc::clone(&self);
        let mut ipc_server = match NamedPipeIpcServer::start(
            &self.options.pipe_name,
            Arc::new(move |req| engine_for_ipc.handle_ipc_request(req)),
        ) {
            Ok(srv) => srv,
            Err(e) => {
                log_err!("Failed to start NamedPipeIpcServer: {e}");
                return;
            }
        };

        // 5. Non-blocking startup EVN tariff verification if stale or unverified
        if should_bg_tariff_check {
            let eng = Arc::clone(&self);
            let _ = thread::Builder::new()
                .name("tariff-check".into())
                .stack_size(512 * 1024)
                .spawn(move || {
                    eng.run_tariff_check(&initial_tariff);
                });
        }

        // 6. Main sampling loop
        let mut last_flush = Instant::now();
        let mut last_summary = Instant::now();
        let mut last_rollup = Instant::now();
        let mut last_retention: Option<Instant> = None;
        let mut last_tariff = Instant::now();

        while !self.stop_flag.load(Ordering::Acquire) {
            let interval_ms = {
                let p = self.pipeline.lock().unwrap();
                let is_idle = p.active_power_state == power_state::IDLE
                    || p.active_power_state == power_state::SLEEP_OR_STANDBY;
                sampling_policy::interval_ms(p.settings.sampling_policy, is_idle)
            };

            let wake_at = Instant::now() + Duration::from_millis(interval_ms);
            while Instant::now() < wake_at && !self.stop_flag.load(Ordering::Acquire) {
                let rem = wake_at.saturating_duration_since(Instant::now());
                thread::sleep(rem.min(Duration::from_millis(100)));
            }
            if self.stop_flag.load(Ordering::Acquire) {
                break;
            }
            if self.is_paused.load(Ordering::Acquire) || self.is_suspended.load(Ordering::Acquire) {
                continue;
            }

            self.run_sampling_cycle();

            let now = Instant::now();
            let need_flush = {
                let p = self.pipeline.lock().unwrap();
                p.pending_samples.len() >= BATCH_FLUSH_MAX_COUNT
                    || now.duration_since(last_flush) >= BATCH_FLUSH_INTERVAL
            };
            if need_flush {
                let mut p = self.pipeline.lock().unwrap();
                self.flush_pending_locked(&mut p, false);
                last_flush = now;
            }

            if now.duration_since(last_summary) >= SUMMARY_REFRESH_INTERVAL {
                self.refresh_period_summaries();
                last_summary = now;
            }

            if now.duration_since(last_rollup) >= ROLLUP_CHECKPOINT_INTERVAL {
                let now_ms = Utc::now().timestamp_millis();
                if let Err(e) = self.db.materialize_incremental_rollups(now_ms) {
                    log_warn!("Incremental rollup failed: {e}");
                }
                let wal_path = format!("{}-wal", self.options.database_path.display());
                let wal_len = fs::metadata(&wal_path).map(|m| m.len()).unwrap_or(0);
                let _ = self.db.checkpoint_wal(wal_len >= WAL_TRUNCATE_THRESHOLD_BYTES);
                let _ = trim_working_set();
                last_rollup = now;
            }

            let retention_due = match last_retention {
                None => self.started_instant.elapsed() >= Duration::from_secs(30),
                Some(prev) => now.duration_since(prev) >= RETENTION_INTERVAL,
            };
            if retention_due {
                let settings_clone = self.pipeline.lock().unwrap().settings.clone();
                let now_ms = Utc::now().timestamp_millis();
                if let Err(e) = self.db.run_retention_and_rollup(now_ms, &settings_clone) {
                    log_warn!("Retention & rollup failed: {e}");
                }
                if let Ok((before, after, vac)) = self.db.compact_database() {
                    if vac || after < before {
                        log_info!(
                            "SQLite compaction completed: Before={:.1} MB, After={:.1} MB, FullVacuum={}",
                            before as f64 / (1024.0 * 1024.0),
                            after as f64 / (1024.0 * 1024.0),
                            vac
                        );
                    }
                }
                let _ = trim_working_set();
                last_retention = Some(now);
            }

            if now.duration_since(last_tariff) >= TARIFF_CHECK_INTERVAL {
                last_tariff = now;
                let eng = Arc::clone(&self);
                let cur_t = self.pipeline.lock().unwrap().tariff.clone();
                let _ = thread::Builder::new()
                    .name("tariff-check".into())
                    .stack_size(512 * 1024)
                    .spawn(move || {
                        eng.run_tariff_check(&cur_t);
                    });
            }
        }

        log_info!("Stopping WattScope Rust Collector...");
        ipc_server.stop();
        self.execute_clean_shutdown_flush();
        log_info!("WattScope Rust Collector stopped cleanly.");
    }

    fn run_sampling_cycle(&self) {
        let mut p = self.pipeline.lock().unwrap();
        if self.is_paused.load(Ordering::Acquire) || self.is_suspended.load(Ordering::Acquire) {
            return;
        }

        let now_utc = Utc::now();
        let now_ms = now_utc.timestamp_millis();
        let ticks = qpc_now();
        let vn_today = vietnam_date_from_utc_ms(now_ms);
        if vn_today != p.today_date_vn {
            p.today_date_vn = vn_today;
            p.today_peak_watts = 0.0;
            p.today_avg_watts = 0.0;
            p.today_energy_kwh = 0.0;
            p.today_cost_vnd = 0.0;
        }

        let mut samples = p.hardware.poll(now_utc, ticks);

        // Optional SmartMeter polling
        if p.settings.smart_meter.enabled {
            let poll_sec = p.settings.smart_meter.poll_interval_seconds.max(1) as u64;
            let due = p
                .last_smart_meter_poll
                .map(|t| t.elapsed() >= Duration::from_secs(poll_sec))
                .unwrap_or(true);
            if due {
                p.last_smart_meter_poll = Some(Instant::now());
                let now_iso = format_utc_rfc3339(now_utc);
                p.latest_smart_meter = poll_smart_meter(
                    &p.settings.smart_meter,
                    &self.options.secrets_file_path,
                    &now_iso,
                    ticks,
                );
            }
            if let Some(ref sm) = p.latest_smart_meter {
                samples.push(sm.clone());
            }
        } else {
            p.latest_smart_meter = None;
        }

        let breakdown = compute_power_breakdown(
            &samples,
            &p.settings.power_model,
            p.calibration.as_ref(),
            now_utc,
            ticks,
        );
        let caps = build_capabilities(&breakdown.component_samples);

        let ext_counter_wh = if p.settings.power_model.operating_mode == operating_mode::HARDWARE_MEASUREMENT {
            p.latest_smart_meter
                .as_ref()
                .filter(|s| s.status == sensor_status::OK)
                .and_then(|s| s.cumulative_energy_wh)
        } else {
            None
        };

        let delta = p.integrator.integrate(&breakdown, ext_counter_wh);
        if let Some(ref gap) = delta.gap_record {
            let _ = self.db.record_gap(gap);
        }

        let step_cost = compute_incremental_sample_cost_vnd(
            delta.delta_kwh,
            p.month_energy_kwh,
            &p.settings,
            &p.tariff,
        );

        p.today_energy_kwh += delta.delta_kwh;
        p.today_cost_vnd += step_cost;
        p.month_energy_kwh += delta.delta_kwh;
        p.month_cost_vnd += step_cost;
        p.last_sample_utc = Some(breakdown.timestamp_utc.clone());

        if delta.integration_method != integration_method::GAP_SKIPPED {
            if delta.delta_time_seconds > 0.0 && delta.delta_time_seconds.is_finite() {
                p.valid_telemetry_hours += delta.delta_time_seconds / 3600.0;
            }
            if p.first_telemetry_date.is_none() {
                p.first_telemetry_date = Some(vn_today);
            }
            if p.last_valid_sample_date_vn != Some(vn_today) {
                if p.valid_telemetry_days == 0 || p.last_valid_sample_date_vn.is_some() {
                    p.valid_telemetry_days += 1;
                }
                p.last_valid_sample_date_vn = Some(vn_today);
            }
        }

        if breakdown.p_total_watts.is_finite() && breakdown.p_total_watts >= 0.0 {
            p.today_peak_watts = p.today_peak_watts.max(breakdown.p_total_watts);
        }

        // Throttled 3s process energy profiling -> 15s persistence aggregation
        let run_app = p
            .last_app_sample_run
            .map(|t| t.elapsed() >= APP_SAMPLE_INTERVAL)
            .unwrap_or(true);
        if run_app {
            let app_delta = p
                .last_app_sample_run
                .map(|t| t.elapsed().min(Duration::from_secs(60)))
                .unwrap_or(Duration::from_secs(1));
            p.last_app_sample_run = Some(Instant::now());
            let app_res = p.app_profiler.sample_processes(&breakdown, app_delta);
            let top20: Vec<AppEnergySample> = app_res.apps.iter().take(20).cloned().collect();
            *self.latest_top_apps.write().unwrap() = top20;

            for app in app_res
                .apps
                .iter()
                .filter(|a| a.attributed_watts >= 0.05 || a.energy_wh > 0.0)
                .take(25)
            {
                let key = app.process_name.to_ascii_lowercase();
                p.app_persist_buf
                    .entry(key)
                    .or_insert_with(|| AppPersistAcc::new(app.process_name.clone()))
                    .add(app);
            }
            if p.last_app_persist_flush.elapsed() >= APP_PERSIST_INTERVAL {
                drain_app_persist_buffer(&mut p);
            }
            p.latest_app_result = Some(app_res);
        }

        let app_ref = p.latest_app_result.as_ref().cloned();
        p.active_power_state = p.power_state_detector.update(&breakdown, app_ref.as_ref());

        let tid = p.tariff.version_id.clone();
        p.pending_samples
            .push((breakdown.clone(), delta.clone(), step_cost, tid));

        let status = self.build_status_locked(&p);
        let snap = self.build_snapshot_locked(&p, breakdown, delta, status.clone(), caps.clone());

        *self.latest_capabilities.write().unwrap() = caps;
        *self.latest_status.write().unwrap() = status;
        *self.latest_snapshot.write().unwrap() = Some(snap);
    }

    fn flush_pending_locked(&self, p: &mut MutablePipeline, force_drain_apps: bool) {
        if !p.pending_samples.is_empty() {
            if let Err(e) = self.db.insert_sample_batch(&p.pending_samples) {
                log_err!("Failed to insert sample batch: {e}");
            } else {
                p.pending_samples.clear();
            }
        }
        if force_drain_apps {
            drain_app_persist_buffer(p);
        }
        if !p.pending_apps.is_empty() {
            if let Err(e) = self.db.insert_app_samples(&p.pending_apps) {
                log_err!("Failed to insert app samples: {e}");
            } else {
                p.pending_apps.clear();
            }
        }
    }

    fn refresh_period_summaries(&self) {
        let now_ms = Utc::now().timestamp_millis();
        let vn_today = vietnam_date_from_utc_ms(now_ms);
        let today_start_ms = vietnam_date_start_utc_ms(vn_today);
        let (cycle_start_date, settings, tariff) = {
            let p = self.pipeline.lock().unwrap();
            let cstart = resolve_billing_cycle_start(vn_today, p.settings.billing_cycle_start_day);
            (cstart, p.settings.clone(), p.tariff.clone())
        };
        let cycle_start_ms = vietnam_date_start_utc_ms(cycle_start_date);

        let today_sum = match self.db.get_summary(today_start_ms, now_ms) {
            Ok(s) => s,
            Err(e) => {
                log_warn!("Today summary query failed: {e}");
                return;
            }
        };
        let cycle_sum = match self.db.get_summary(cycle_start_ms, now_ms) {
            Ok(s) => s,
            Err(e) => {
                log_warn!("Cycle summary query failed: {e}");
                return;
            }
        };
        let coverage = self.db.get_telemetry_coverage(cycle_start_ms, now_ms).ok();
        let today_slices = self.db.get_daily_energy_slices(vn_today, vn_today).unwrap_or_default();
        let cycle_slices = self.db.get_daily_energy_slices(cycle_start_date, vn_today).unwrap_or_default();

        let today_bill = calculate_cost(
            vn_today,
            vn_today,
            today_sum.total_energy_kwh,
            settings.base_household_monthly_kwh,
            settings.billing_mode,
            &tariff,
            settings.fixed_rate_vnd,
            settings.include_vat,
            &today_slices,
        );
        let cycle_bill = calculate_cost(
            cycle_start_date,
            vn_today,
            cycle_sum.total_energy_kwh,
            settings.base_household_monthly_kwh,
            settings.billing_mode,
            &tariff,
            settings.fixed_rate_vnd,
            settings.include_vat,
            &cycle_slices,
        );

        let mut p = self.pipeline.lock().unwrap();
        let pending_kwh: f64 = p.pending_samples.iter().map(|x| x.1.delta_kwh).sum();
        let pending_cost: f64 = p.pending_samples.iter().map(|x| x.2).sum();
        let pending_peak: f64 = p
            .pending_samples
            .iter()
            .map(|x| x.0.p_total_watts)
            .fold(0.0, f64::max);
        let pending_valid_hrs: f64 = p
            .pending_samples
            .iter()
            .filter(|x| {
                x.1.integration_method != integration_method::GAP_SKIPPED
                    && x.1.delta_time_seconds > 0.0
                    && x.1.delta_time_seconds.is_finite()
            })
            .map(|x| x.1.delta_time_seconds / 3600.0)
            .sum();

        p.today_energy_kwh = today_sum.total_energy_kwh + pending_kwh;
        p.today_cost_vnd = today_bill.total_cost_inc_vat_vnd + pending_cost;
        p.today_peak_watts = p.today_peak_watts.max(today_sum.peak_watts).max(pending_peak);
        if today_sum.avg_watts > 0.0 {
            p.today_avg_watts = today_sum.avg_watts;
        }
        p.month_energy_kwh = cycle_sum.total_energy_kwh + pending_kwh;
        p.month_cost_vnd = cycle_bill.total_cost_inc_vat_vnd + pending_cost;

        if let Some(cov) = coverage {
            p.valid_telemetry_hours = (cov.valid_active_hours + pending_valid_hrs).max(0.0);
            p.first_telemetry_date = cov.first_date_in_cycle.or(p.first_telemetry_date);
            p.valid_telemetry_days = cov
                .valid_active_days
                .max(if p.first_telemetry_date.is_some() { 1 } else { 0 });
        }

        if let Some(ref mut snap) = *self.latest_snapshot.write().unwrap() {
            snap.today_energy_kwh = round_n(p.today_energy_kwh, 6);
            snap.today_cost_vnd = p.today_cost_vnd.round();
            snap.month_energy_kwh = round_n(p.month_energy_kwh, 6);
            snap.month_cost_vnd = p.month_cost_vnd.round();
            snap.today_avg_watts = round_n(p.today_avg_watts, 2);
            snap.today_peak_watts = round_n(p.today_peak_watts, 2);
            snap.valid_telemetry_hours = round_n(p.valid_telemetry_hours, 3);
            snap.valid_telemetry_days = p.valid_telemetry_days;
            snap.first_telemetry_date_in_cycle =
                p.first_telemetry_date.map(|d| d.format("%Y-%m-%d").to_string());
        }
    }

    fn run_tariff_check(&self, current: &TariffSchedule) -> TariffUpdateOutcome {
        let outcome = check_evn_tariffs_live(current);
        if outcome.status == tariff_update_status::UPDATED {
            if let Some(ref sched) = outcome.schedule {
                if self.db.save_tariff(sched).is_ok() {
                    self.pipeline.lock().unwrap().tariff = sched.clone();
                    log_info!("Tariff updated to {} from {}", sched.version_id, sched.source_url);
                }
            }
        } else {
            log_info!("Tariff check completed: status={}, msg={}", outcome.status, outcome.message);
        }
        let _ = trim_working_set();
        outcome
    }

    fn execute_clean_shutdown_flush(&self) {
        let mut p = self.pipeline.lock().unwrap();
        if p.shutdown_flushed {
            return;
        }
        p.shutdown_flushed = true;

        if self.is_paused.load(Ordering::Acquire) {
            if let Some(start_utc) = p.paused_at_utc.take() {
                let gap = EnergyGapRecord {
                    id: Uuid::new_v4().simple().to_string(),
                    start_utc,
                    end_utc: format_utc_rfc3339(Utc::now()),
                    reason: gap_reason::MONITORING_PAUSED,
                    unmeasured_estimate_flag: false,
                    note: "Monitoring paused by user; closed cleanly on service shutdown.".into(),
                };
                let _ = self.db.record_gap(&gap);
            }
            self.is_paused.store(false, Ordering::SeqCst);
        }

        self.flush_pending_locked(&mut p, true);
        let _ = self.db.materialize_incremental_rollups(Utc::now().timestamp_millis());
        let _ = self.db.checkpoint_wal(true);
        self.write_clean_shutdown_marker();
    }

    fn handle_ipc_request(&self, req: IpcRequest) -> IpcResponse {
        let cmd = req.command.trim();
        let corr = req.correlation_id;

        match cmd {
            "GetLiveSnapshot" => {
                let guard = self.latest_snapshot.read().unwrap();
                match guard.as_ref() {
                    Some(snap) => IpcResponse::ok_json(snap, corr),
                    None => IpcResponse::err("Initial telemetry snapshot not yet ready.", corr),
                }
            }

            "GetCapabilityMatrix" => {
                let caps = self.latest_capabilities.read().unwrap();
                IpcResponse::ok_json(&*caps, corr)
            }

            "GetServiceStatus" | "GetStatus" => {
                let mut st = self.latest_status.read().unwrap().clone();
                st.uptime_seconds = round_n(self.started_instant.elapsed().as_secs_f64(), 1);
                st.is_monitoring_paused = self.is_paused.load(Ordering::Acquire);
                IpcResponse::ok_json(&st, corr)
            }

            "GetRecentTimeline" => {
                let now = Utc::now();
                let query = req
                    .payload_json
                    .as_deref()
                    .and_then(|s| serde_json::from_str::<TimelineQuery>(s).ok())
                    .unwrap_or(TimelineQuery {
                        from_utc: format_utc_rfc3339(now - chrono::Duration::hours(1)),
                        to_utc: format_utc_rfc3339(now),
                        resolution: timeline_resolution::RAW,
                        max_points: 2000,
                    });
                match self.db.get_timeline(&query) {
                    Ok(res) => IpcResponse::ok_json(&res, corr),
                    Err(e) => IpcResponse::err(e.to_string(), corr),
                }
            }

            "GetAppEnergy" => {
                let now_ms = Utc::now().timestamp_millis();
                #[derive(serde::Deserialize)]
                #[serde(rename_all = "camelCase")]
                struct AppReq {
                    #[serde(alias = "FromUtc")]
                    from_utc: Option<String>,
                    #[serde(alias = "ToUtc")]
                    to_utc: Option<String>,
                    #[serde(alias = "Limit")]
                    limit: Option<usize>,
                }
                let parsed = req
                    .payload_json
                    .as_deref()
                    .and_then(|s| serde_json::from_str::<AppReq>(s).ok());
                let from_ms = parsed
                    .as_ref()
                    .and_then(|r| r.from_utc.as_deref())
                    .and_then(parse_utc_ms)
                    .unwrap_or(now_ms - 3_600_000);
                let to_ms = parsed
                    .as_ref()
                    .and_then(|r| r.to_utc.as_deref())
                    .and_then(parse_utc_ms)
                    .unwrap_or(now_ms);
                let limit = parsed.and_then(|r| r.limit).filter(|&l| l > 0).unwrap_or(20);

                match self.db.get_top_apps(from_ms, to_ms, limit) {
                    Ok(mut apps) => {
                        if apps.is_empty() {
                            let cached = self.latest_top_apps.read().unwrap();
                            apps = cached.iter().take(limit).cloned().collect();
                        }
                        IpcResponse::ok_json(&apps, corr)
                    }
                    Err(e) => IpcResponse::err(e.to_string(), corr),
                }
            }

            "ReloadConfig" => {
                let loaded_settings = self.db.load_settings().ok();
                let loaded_cal = self.db.get_active_calibration().ok().flatten();
                let loaded_tariff = self.db.get_active_tariff().ok().flatten();
                let mut p = self.pipeline.lock().unwrap();
                if let Some(s) = loaded_settings {
                    let old_pol = p.settings.sampling_policy;
                    p.settings = s;
                    if old_pol != p.settings.sampling_policy {
                        { let pol = p.settings.sampling_policy; p.integrator.reset(pol); }
                    }
                }
                p.calibration = loaded_cal;
                if let Some(t) = loaded_tariff {
                    p.tariff = t;
                }
                let st = self.build_status_locked(&p);
                *self.latest_status.write().unwrap() = st;
                IpcResponse {
                    success: true,
                    error: None,
                    payload_json: Some("true".into()),
                    correlation_id: corr,
                }
            }

            "TriggerTariffCheck" => {
                let cur = self.pipeline.lock().unwrap().tariff.clone();
                let outcome = self.run_tariff_check(&cur);
                IpcResponse::ok_json(&outcome, corr)
            }

            "SyncSmartMeterNow" => {
                let mut p = self.pipeline.lock().unwrap();
                p.last_smart_meter_poll = None;
                let now_iso = format_utc_rfc3339(Utc::now());
                let sample = poll_smart_meter(
                    &p.settings.smart_meter,
                    &self.options.secrets_file_path,
                    &now_iso,
                    qpc_now(),
                );
                let ok = sample.is_some();
                p.latest_smart_meter = sample;
                IpcResponse::ok_json(&ok, corr)
            }

            "SetSamplingProfile" => {
                let Some(pol) = parse_sampling_policy(req.payload_json.as_deref()) else {
                    return IpcResponse::err("Invalid SamplingPolicy payload.", corr);
                };
                let mut p = self.pipeline.lock().unwrap();
                p.settings.sampling_policy = pol;
                let _ = self.db.save_settings(&p.settings);
                p.integrator.reset(pol);
                let st = self.build_status_locked(&p);
                *self.latest_status.write().unwrap() = st.clone();
                if let Some(ref mut snap) = *self.latest_snapshot.write().unwrap() {
                    snap.sampling_policy = pol;
                    snap.service_status = Some(st);
                }
                IpcResponse {
                    success: true,
                    error: None,
                    payload_json: Some("true".into()),
                    correlation_id: corr,
                }
            }

            "SaveSmartMeterSecret" => {
                #[derive(serde::Deserialize)]
                #[serde(rename_all = "camelCase")]
                struct SecretReq {
                    #[serde(alias = "SecretKey")]
                    secret_key: String,
                    #[serde(alias = "SecretValue")]
                    secret_value: Option<String>,
                }
                let parsed = req
                    .payload_json
                    .as_deref()
                    .and_then(|s| serde_json::from_str::<SecretReq>(s).ok());
                match parsed {
                    Some(sr) if !sr.secret_key.trim().is_empty() => {
                        match save_secret(
                            &self.options.secrets_file_path,
                            &sr.secret_key,
                            sr.secret_value.as_deref().unwrap_or(""),
                        ) {
                            Ok(()) => IpcResponse {
                                success: true,
                                error: None,
                                payload_json: Some("true".into()),
                                correlation_id: corr,
                            },
                            Err(e) => IpcResponse::err(e, corr),
                        }
                    }
                    _ => IpcResponse::err("Invalid SaveSmartMeterSecretRequest payload.", corr),
                }
            }

            "ExportBackup" => {
                let dest = parse_backup_dest(req.payload_json.as_deref()).unwrap_or_else(|| {
                    self.options
                        .backups_directory
                        .join(format!("wattscope-backup-{}.db", Utc::now().format("%Y%m%d%H%M%S")))
                });
                {
                    let mut p = self.pipeline.lock().unwrap();
                    self.flush_pending_locked(&mut p, true);
                }
                match self.db.backup_database(&dest) {
                    Ok(()) => IpcResponse::ok_json(&dest.to_string_lossy().to_string(), corr),
                    Err(e) => IpcResponse::err(e.to_string(), corr),
                }
            }

            "PauseMonitoring" => {
                let mut p = self.pipeline.lock().unwrap();
                if !self.is_paused.swap(true, Ordering::SeqCst) {
                    p.paused_at_utc = Some(format_utc_rfc3339(Utc::now()));
                    self.flush_pending_locked(&mut p, true);
                    { let pol = p.settings.sampling_policy; p.integrator.reset(pol); }
                    log_info!("Monitoring paused via IPC.");
                }
                let st = self.build_status_locked(&p);
                *self.latest_status.write().unwrap() = st.clone();
                if let Some(ref mut snap) = *self.latest_snapshot.write().unwrap() {
                    snap.is_monitoring_paused = true;
                    snap.service_status = Some(st.clone());
                }
                IpcResponse::ok_json(&st, corr)
            }

            "ResumeMonitoring" => {
                let mut p = self.pipeline.lock().unwrap();
                if self.is_paused.swap(false, Ordering::SeqCst) {
                    let end_utc = format_utc_rfc3339(Utc::now());
                    let start_utc = p.paused_at_utc.take().unwrap_or_else(|| end_utc.clone());
                    { let pol = p.settings.sampling_policy; p.integrator.reset(pol); }
                    let gap = EnergyGapRecord {
                        id: Uuid::new_v4().simple().to_string(),
                        start_utc,
                        end_utc,
                        reason: gap_reason::MONITORING_PAUSED,
                        unmeasured_estimate_flag: false,
                        note: "Monitoring paused by user via System Tray / IPC; power not extrapolated.".into(),
                    };
                    let _ = self.db.record_gap(&gap);
                    log_info!("Monitoring resumed via IPC.");
                }
                let st = self.build_status_locked(&p);
                *self.latest_status.write().unwrap() = st.clone();
                if let Some(ref mut snap) = *self.latest_snapshot.write().unwrap() {
                    snap.is_monitoring_paused = false;
                    snap.service_status = Some(st.clone());
                }
                IpcResponse::ok_json(&st, corr)
            }

            "ShutdownService" => {
                self.execute_clean_shutdown_flush();
                log_info!("ShutdownService IPC received: stopping collector cleanly.");
                let stop_flag = Arc::clone(&self.stop_flag);
                let _ = thread::spawn(move || {
                    thread::sleep(Duration::from_millis(75));
                    stop_flag.store(true, Ordering::SeqCst);
                });
                IpcResponse {
                    success: true,
                    error: None,
                    payload_json: Some("true".into()),
                    correlation_id: corr,
                }
            }

            "TriggerIntegrityCheck" => match self.db.run_integrity_check() {
                Ok(rep) => IpcResponse::ok_json(&rep, corr),
                Err(e) => IpcResponse::err(e.to_string(), corr),
            },

            "GetBillingSummary" => {
                let now_ms = Utc::now().timestamp_millis();
                let vn_today = vietnam_date_from_utc_ms(now_ms);
                let (settings, tariff) = {
                    let p = self.pipeline.lock().unwrap();
                    (p.settings.clone(), p.tariff.clone())
                };
                let cstart = resolve_billing_cycle_start(vn_today, settings.billing_cycle_start_day);
                let cstart_ms = vietnam_date_start_utc_ms(cstart);
                let total_kwh = self
                    .db
                    .get_summary(cstart_ms, now_ms)
                    .map(|s| s.total_energy_kwh)
                    .unwrap_or(0.0);
                let slices = self
                    .db
                    .get_daily_energy_slices(cstart, vn_today)
                    .unwrap_or_default();
                let res = calculate_cost(
                    cstart,
                    vn_today,
                    total_kwh,
                    settings.base_household_monthly_kwh,
                    settings.billing_mode,
                    &tariff,
                    settings.fixed_rate_vnd,
                    settings.include_vat,
                    &slices,
                );
                IpcResponse::ok_json(&res, corr)
            }

            _ => IpcResponse::err(format!("Unknown IPC command '{cmd}'."), corr),
        }
    }

    fn build_status_locked(&self, p: &MutablePipeline) -> ServiceStatusDto {
        let interval_ms = sampling_policy::interval_ms(p.settings.sampling_policy, false) as i32;
        let db_size = fs::metadata(&self.options.database_path)
            .map(|m| m.len() as i64)
            .unwrap_or(0);
        ServiceStatusDto {
            mode: self.options.collector_mode_label().to_string(),
            is_elevated: self.options.is_elevated,
            database_path: self.options.database_path.to_string_lossy().into_owned(),
            uptime_seconds: round_n(self.started_instant.elapsed().as_secs_f64(), 1),
            active_sample_interval_ms: interval_ms,
            last_sample_utc: p.last_sample_utc.clone(),
            db_size_bytes: db_size,
            active_providers: self.provider_names.clone(),
            is_monitoring_paused: self.is_paused.load(Ordering::Acquire),
        }
    }

    fn build_snapshot_locked(
        &self,
        p: &MutablePipeline,
        breakdown: PowerBreakdown,
        delta: EnergyDeltaResult,
        status: ServiceStatusDto,
        capabilities: Vec<SensorCapabilityEntry>,
    ) -> LiveSnapshotDto {
        let vi = !p.settings.language.to_ascii_lowercase().starts_with("en");
        let mut warnings = Vec::new();
        if let Some(ref w) = p.integrity_warning {
            warnings.push(if vi {
                format!("Cảnh báo toàn vẹn cơ sở dữ liệu: {w}")
            } else {
                format!("Database integrity notice: {w}")
            });
        }
        if !p.tariff.verified_from_official_web {
            warnings.push(if vi {
                "Biểu giá đang dùng bản tham chiếu nội bộ (chờ xác minh trực tuyến từ EVN).".into()
            } else {
                "Tariff schedule using embedded reference seed (live EVN web verification pending).".into()
            });
        }
        if !p.settings.power_model.psu.is_user_configured
            && p.calibration.as_ref().map_or(true, |c| c.sample_count <= 0)
        {
            warnings.push(if vi {
                "Đang dùng đường cong PSU mặc định generic 450W chưa chứng nhận (hiệu suất ~72%) cho đến khi hiệu chỉnh.".into()
            } else {
                "PSU curve uses generic 450W uncertified default (~72% efficiency) until calibrated.".into()
            });
        }

        let pc_ac = breakdown.p_pc_ac_watts.max(0.0);
        let (sys_bg, unalloc) = if let Some(ref app) = p.latest_app_result {
            (app.system_background_watts, app.unallocated_watts)
        } else {
            (0.0, pc_ac)
        };

        LiveSnapshotDto {
            breakdown,
            last_energy_delta: Some(delta),
            today_energy_kwh: round_n(p.today_energy_kwh, 6),
            today_cost_vnd: p.today_cost_vnd.round(),
            month_energy_kwh: round_n(p.month_energy_kwh, 6),
            month_cost_vnd: p.month_cost_vnd.round(),
            active_power_state: p.active_power_state,
            top_apps: self.latest_top_apps.read().unwrap().clone(),
            active_tariff: Some(p.tariff.clone()),
            sampling_policy: p.settings.sampling_policy,
            is_elevated: self.options.is_elevated,
            collector_mode: self.options.collector_mode_label().to_string(),
            service_version: SERVICE_VERSION.to_string(),
            capabilities,
            warnings,
            service_status: Some(status),
            is_monitoring_paused: self.is_paused.load(Ordering::Acquire),
            today_avg_watts: round_n(p.today_avg_watts, 2),
            today_peak_watts: round_n(p.today_peak_watts, 2),
            system_background_watts: round_n(sys_bg, 2),
            unallocated_watts: round_n(unalloc, 2),
            valid_telemetry_hours: round_n(p.valid_telemetry_hours, 3),
            valid_telemetry_days: p.valid_telemetry_days,
            first_telemetry_date_in_cycle: p
                .first_telemetry_date
                .map(|d| d.format("%Y-%m-%d").to_string()),
        }
    }

    fn consume_clean_shutdown_marker(&self) -> bool {
        if self.options.clean_shutdown_marker_path.exists() {
            let _ = fs::remove_file(&self.options.clean_shutdown_marker_path);
            true
        } else {
            false
        }
    }

    fn write_clean_shutdown_marker(&self) {
        let _ = fs::create_dir_all(&self.options.data_directory);
        let _ = fs::write(
            &self.options.clean_shutdown_marker_path,
            format_utc_rfc3339(Utc::now()),
        );
    }
}

fn drain_app_persist_buffer(p: &mut MutablePipeline) {
    for (_, acc) in p.app_persist_buf.drain() {
        p.pending_apps.push(acc.into_sample());
    }
    p.last_app_persist_flush = Instant::now();
}

fn resolve_billing_cycle_start(today: NaiveDate, start_day: i32) -> NaiveDate {
    let target_day = start_day.clamp(1, 28) as u32;
    if today.day() >= target_day {
        NaiveDate::from_ymd_opt(today.year(), today.month(), target_day).unwrap_or(today)
    } else if today.month() == 1 {
        NaiveDate::from_ymd_opt(today.year() - 1, 12, target_day).unwrap_or(today)
    } else {
        NaiveDate::from_ymd_opt(today.year(), today.month() - 1, target_day).unwrap_or(today)
    }
}

fn parse_sampling_policy(payload: Option<&str>) -> Option<i32> {
    let raw = payload?.trim();
    if raw.is_empty() {
        return None;
    }
    let val: serde_json::Value = serde_json::from_str(raw).ok()?;
    let target = if let Some(obj) = val.as_object() {
        obj.get("samplingPolicy")
            .or_else(|| obj.get("SamplingPolicy"))
            .or_else(|| obj.get("policy"))
            .unwrap_or(&val)
    } else {
        &val
    };
    if let Some(n) = target.as_i64() {
        if (0..=5).contains(&n) {
            return Some(n as i32);
        }
    }
    if let Some(s) = target.as_str() {
        return match s.to_ascii_lowercase().as_str() {
            "ms500" => Some(sampling_policy::MS_500),
            "sec1" => Some(sampling_policy::SEC_1),
            "sec2" => Some(sampling_policy::SEC_2),
            "sec5" => Some(sampling_policy::SEC_5),
            "adaptive" => Some(sampling_policy::ADAPTIVE),
            "lowpower" => Some(sampling_policy::LOW_POWER),
            _ => None,
        };
    }
    None
}

fn parse_backup_dest(payload: Option<&str>) -> Option<PathBuf> {
    let raw = payload?.trim();
    if raw.is_empty() {
        return None;
    }
    if raw.starts_with('{') {
        let v: serde_json::Value = serde_json::from_str(raw).ok()?;
        let s = v
            .get("destinationPath")
            .or_else(|| v.get("DestinationPath"))
            .and_then(|x| x.as_str())?;
        if !s.trim().is_empty() {
            return Some(PathBuf::from(s));
        }
    } else if let Ok(s) = serde_json::from_str::<String>(raw) {
        if !s.trim().is_empty() {
            return Some(PathBuf::from(s));
        }
    }
    None
}
