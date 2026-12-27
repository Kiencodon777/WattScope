use crate::billing::DailyEnergySlice;
use crate::models::*;
use chrono::{DateTime, NaiveDate, Utc};
use rusqlite::{backup::Backup, params, Connection, OpenFlags, OptionalExtension, Transaction};
use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::Duration;

const MINUTE_MS: i64 = 60_000;
const HOUR_MS: i64 = 3_600_000;
const DAY_MS: i64 = 86_400_000;
const ROLLUP_WATERMARK_KEY: &str = "rollup_watermark_utc_ms";
const APP_ROLLUP_WATERMARK_KEY: &str = "app_rollup_watermark_utc_ms";

pub struct TelemetryCoverage {
    pub valid_active_hours: f64,
    pub valid_active_days: i32,
    pub first_date_in_cycle: Option<NaiveDate>,
}

#[allow(dead_code)]
pub struct PeriodSummary {
    pub total_energy_kwh: f64,
    pub total_cost_vnd: f64,
    pub avg_watts: f64,
    pub peak_watts: f64,
}

pub struct SqliteDatabase {
    db_path: PathBuf,
    backup_dir: PathBuf,
    write_lock: Mutex<()>,
    last_dedup_json: Mutex<Option<String>>,
}

impl SqliteDatabase {
    pub fn new(db_path: PathBuf, backup_dir: PathBuf) -> Self {
        Self {
            db_path,
            backup_dir,
            write_lock: Mutex::new(()),
            last_dedup_json: Mutex::new(None),
        }
    }

    #[allow(dead_code)]
    pub fn path(&self) -> &Path {
        &self.db_path
    }

    fn open_conn(&self) -> rusqlite::Result<Connection> {
        let conn = Connection::open_with_flags(
            &self.db_path,
            OpenFlags::SQLITE_OPEN_READ_WRITE
                | OpenFlags::SQLITE_OPEN_CREATE
                | OpenFlags::SQLITE_OPEN_NO_MUTEX,
        )?;
        apply_pragmas(&conn)?;
        Ok(conn)
    }

    pub fn initialize(&self) -> rusqlite::Result<DatabaseIntegrityReport> {
        let _g = self.write_lock.lock().unwrap();
        if let Some(parent) = self.db_path.parent() {
            let _ = fs::create_dir_all(parent);
        }
        let _ = fs::create_dir_all(&self.backup_dir);

        let conn = self.open_conn()?;
        apply_migrations(&conn)?;

        // Fast quick_check on startup (matches v2.1.0 low-latency startup)
        let detail: String = conn
            .query_row("PRAGMA quick_check;", [], |r| r.get(0))
            .unwrap_or_else(|e| e.to_string());
        let passed = detail.eq_ignore_ascii_case("ok");
        Ok(DatabaseIntegrityReport {
            passed,
            detail,
            checked_utc: format_utc_rfc3339(Utc::now()),
            backup_restored_path: None,
        })
    }

    pub fn run_integrity_check(&self) -> rusqlite::Result<DatabaseIntegrityReport> {
        let conn = self.open_conn()?;
        let mut stmt = conn.prepare("PRAGMA integrity_check;")?;
        let rows: Vec<String> = stmt
            .query_map([], |r| r.get::<_, String>(0))?
            .filter_map(Result::ok)
            .collect();
        let passed = rows.len() == 1 && rows[0].eq_ignore_ascii_case("ok");
        let detail = if passed {
            "ok".to_string()
        } else {
            rows.join("; ")
        };
        Ok(DatabaseIntegrityReport {
            passed,
            detail,
            checked_utc: format_utc_rfc3339(Utc::now()),
            backup_restored_path: None,
        })
    }

    pub fn load_settings(&self) -> rusqlite::Result<AppSettings> {
        let conn = self.open_conn()?;
        let raw: Option<String> = conn
            .query_row(
                "SELECT value_json FROM settings_kv WHERE key = 'app_settings' LIMIT 1;",
                [],
                |r| r.get(0),
            )
            .optional()?;
        if let Some(json) = raw {
            if let Ok(settings) = serde_json::from_str::<AppSettings>(&json) {
                return Ok(settings);
            }
        }
        Ok(AppSettings::default())
    }

    pub fn save_settings(&self, settings: &AppSettings) -> rusqlite::Result<()> {
        let _g = self.write_lock.lock().unwrap();
        let mut conn = self.open_conn()?;
        let tx = conn.transaction()?;
        let now_iso = format_utc_rfc3339(Utc::now());
        let json = serde_json::to_string(settings).unwrap_or_else(|_| "{}".into());
        upsert_setting_kv(&tx, "app_settings", &json, &now_iso)?;
        tx.commit()?;
        Ok(())
    }

    pub fn get_active_tariff(&self) -> rusqlite::Result<Option<TariffSchedule>> {
        let conn = self.open_conn()?;
        conn.query_row(
            "SELECT version_id, source_kind, verified_from_official_web, effective_from_utc,
                    vat_rate, tiers_json, average_reference_rate_vnd, source_url,
                    content_sha256, fetched_utc, decision_title
             FROM tariffs WHERE is_active = 1
             ORDER BY effective_from_unix_ms DESC LIMIT 1;",
            [],
            |r| {
                let tiers_json: String = r.get(5)?;
                let tiers: Vec<TariffTier> = serde_json::from_str(&tiers_json).unwrap_or_default();
                let vat_str: String = r.get(4)?;
                let avg_str: Option<String> = r.get(6)?;
                Ok(TariffSchedule {
                    version_id: r.get(0)?,
                    source_kind: r.get(1)?,
                    verified_from_official_web: r.get::<_, i32>(2)? != 0,
                    effective_from_utc: r.get(3)?,
                    vat_rate: vat_str.parse::<f64>().unwrap_or(0.08),
                    tiers,
                    average_reference_rate_vnd: avg_str.and_then(|s| s.parse::<f64>().ok()),
                    source_url: r.get(7)?,
                    content_sha256: r.get(8)?,
                    fetched_utc: r.get(9)?,
                    decision_title: r.get(10)?,
                })
            },
        )
        .optional()
    }

    pub fn save_tariff(&self, schedule: &TariffSchedule) -> rusqlite::Result<()> {
        let _g = self.write_lock.lock().unwrap();
        let mut conn = self.open_conn()?;
        let tx = conn.transaction()?;
        tx.execute("UPDATE tariffs SET is_active = 0 WHERE is_active = 1;", [])?;
        let eff_ms = parse_utc_ms(&schedule.effective_from_utc).unwrap_or_else(|| Utc::now().timestamp_millis());
        let tiers_json = serde_json::to_string(&schedule.tiers).unwrap_or_else(|_| "[]".into());
        let avg_str = schedule.average_reference_rate_vnd.map(|v| format!("{v}"));
        tx.execute(
            "INSERT INTO tariffs (
                version_id, source_kind, verified_from_official_web, effective_from_utc,
                effective_from_unix_ms, vat_rate, tiers_json, average_reference_rate_vnd,
                source_url, content_sha256, fetched_utc, decision_title, is_active
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, 1)
            ON CONFLICT(version_id) DO UPDATE SET
                source_kind = excluded.source_kind,
                verified_from_official_web = excluded.verified_from_official_web,
                effective_from_utc = excluded.effective_from_utc,
                effective_from_unix_ms = excluded.effective_from_unix_ms,
                vat_rate = excluded.vat_rate,
                tiers_json = excluded.tiers_json,
                average_reference_rate_vnd = excluded.average_reference_rate_vnd,
                source_url = excluded.source_url,
                content_sha256 = excluded.content_sha256,
                fetched_utc = excluded.fetched_utc,
                decision_title = excluded.decision_title,
                is_active = 1;",
            params![
                schedule.version_id,
                schedule.source_kind,
                if schedule.verified_from_official_web { 1 } else { 0 },
                schedule.effective_from_utc,
                eff_ms,
                format!("{}", schedule.vat_rate),
                tiers_json,
                avg_str,
                schedule.source_url,
                schedule.content_sha256,
                schedule.fetched_utc,
                schedule.decision_title,
            ],
        )?;
        tx.commit()?;
        Ok(())
    }

    pub fn get_active_calibration(&self) -> rusqlite::Result<Option<CalibrationProfile>> {
        let conn = self.open_conn()?;
        let raw: Option<String> = conn
            .query_row(
                "SELECT profile_json FROM calibration_profiles WHERE is_active = 1 ORDER BY updated_utc DESC LIMIT 1;",
                [],
                |r| r.get(0),
            )
            .optional()?;
        Ok(raw.and_then(|j| serde_json::from_str::<CalibrationProfile>(&j).ok()))
    }

    pub fn get_last_sample_timestamp_ms(&self) -> rusqlite::Result<Option<i64>> {
        let conn = self.open_conn()?;
        conn.query_row(
            "SELECT MAX(ts) FROM (
                SELECT MAX(timestamp_unix_ms) AS ts FROM samples_raw
                UNION ALL
                SELECT MAX(bucket_start_unix_ms) AS ts FROM rollups_minute
            );",
            [],
            |r| r.get::<_, Option<i64>>(0),
        )
    }

    pub fn record_gap(&self, gap: &EnergyGapRecord) -> rusqlite::Result<()> {
        let _g = self.write_lock.lock().unwrap();
        let conn = self.open_conn()?;
        let start_ms = parse_utc_ms(&gap.start_utc).unwrap_or_else(|| Utc::now().timestamp_millis());
        let end_ms = parse_utc_ms(&gap.end_utc).unwrap_or(start_ms);
        conn.execute(
            "INSERT OR REPLACE INTO energy_gaps (
                id, start_utc, start_unix_ms, end_utc, end_unix_ms,
                reason, unmeasured_estimate_flag, note
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8);",
            params![
                gap.id,
                gap.start_utc,
                start_ms,
                gap.end_utc,
                end_ms,
                gap.reason,
                if gap.unmeasured_estimate_flag { 1 } else { 0 },
                gap.note,
            ],
        )?;
        Ok(())
    }

    pub fn insert_sample_batch(
        &self,
        batch: &[(PowerBreakdown, EnergyDeltaResult, f64, String)],
    ) -> rusqlite::Result<()> {
        if batch.is_empty() {
            return Ok(());
        }
        let _g = self.write_lock.lock().unwrap();
        let mut conn = self.open_conn()?;
        let tx = conn.transaction()?;

        {
            let mut sample_stmt = tx.prepare_cached(
                "INSERT INTO samples_raw (
                    timestamp_utc, timestamp_unix_ms, monotonic_ticks,
                    p_dc_watts, p_pc_ac_watts, p_psu_loss_watts, p_monitors_watts, p_external_watts, p_total_watts,
                    psu_efficiency, psu_load_fraction, operating_mode, overall_measurement_type,
                    confidence_score, confidence_level,
                    delta_kwh, delta_time_seconds, integration_method,
                    cost_vnd, tariff_version_id, dedup_notes, excluded_sensors
                ) VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10,?11,?12,?13,?14,?15,?16,?17,?18,?19,?20,?21,?22);",
            )?;
            let mut comp_stmt = tx.prepare_cached(
                "INSERT INTO component_samples_raw (
                    sample_id, timestamp_unix_ms, device_id, component_id, sensor_id, sensor_name,
                    provider, category, power_watts, apparent_power_va, power_factor,
                    voltage_volts, current_amps, cumulative_energy_wh, energy_wh,
                    measurement_scope, measurement_type, confidence_score, confidence_level,
                    status, calibration_version
                ) VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10,?11,?12,?13,?14,?15,?16,?17,?18,?19,?20,?21);",
            )?;

            let mut last_dedup = self.last_dedup_json.lock().unwrap();

            for (bd, delta, cost_vnd, tariff_id) in batch {
                let ts_ms = parse_utc_ms(&bd.timestamp_utc).unwrap_or_else(|| Utc::now().timestamp_millis());
                let cur_dedup = if !bd.deduplication_notes.is_empty() {
                    serde_json::to_string(&bd.deduplication_notes).ok()
                } else {
                    None
                };
                let dedup_to_write = match (&cur_dedup, last_dedup.as_ref()) {
                    (Some(c), Some(prev)) if c == prev => None,
                    (Some(c), _) => Some(c.clone()),
                    _ => None,
                };
                if cur_dedup.is_some() {
                    *last_dedup = cur_dedup;
                }
                let excluded_json = if !bd.excluded_sensor_ids.is_empty() {
                    serde_json::to_string(&bd.excluded_sensor_ids).ok()
                } else {
                    None
                };
                let cost_text = if *cost_vnd == 0.0 || !cost_vnd.is_finite() {
                    "0".to_string()
                } else {
                    format!("{cost_vnd:.6}")
                };
                let tid = if tariff_id.trim().is_empty() {
                    DECISION_2892_VERSION_ID
                } else {
                    tariff_id.as_str()
                };

                sample_stmt.execute(params![
                    bd.timestamp_utc,
                    ts_ms,
                    bd.monotonic_ticks,
                    sanitize_real(bd.p_dc_watts),
                    sanitize_real(bd.p_pc_ac_watts),
                    sanitize_real(bd.p_psu_loss_watts),
                    sanitize_real(bd.p_monitors_watts),
                    sanitize_real(bd.p_external_watts),
                    sanitize_real(bd.p_total_watts),
                    sanitize_real(bd.psu_efficiency),
                    sanitize_real(bd.psu_load_fraction),
                    bd.operating_mode,
                    bd.overall_measurement_type,
                    sanitize_real(bd.overall_confidence.score),
                    bd.overall_confidence.level,
                    sanitize_real(delta.delta_kwh),
                    sanitize_real(delta.delta_time_seconds),
                    delta.integration_method,
                    cost_text,
                    tid,
                    dedup_to_write,
                    excluded_json,
                ])?;

                let sample_id = tx.last_insert_rowid();
                for comp in &bd.component_samples {
                    let comp_wh = if delta.integration_method != integration_method::GAP_SKIPPED
                        && delta.delta_time_seconds > 0.0
                    {
                        comp.power_watts
                            .filter(|w| w.is_finite() && *w >= 0.0)
                            .map(|w| w * delta.delta_time_seconds / 3600.0)
                            .unwrap_or(0.0)
                    } else {
                        0.0
                    };
                    comp_stmt.execute(params![
                        sample_id,
                        ts_ms,
                        comp.device_id,
                        comp.component_id,
                        comp.sensor_id,
                        comp.sensor_name,
                        comp.provider,
                        comp.category,
                        opt_real(comp.power_watts),
                        opt_real(comp.apparent_power_va),
                        opt_real(comp.power_factor),
                        opt_real(comp.voltage_volts),
                        opt_real(comp.current_amps),
                        opt_real(comp.cumulative_energy_wh),
                        sanitize_real(comp_wh),
                        comp.measurement_scope,
                        comp.measurement_type,
                        sanitize_real(comp.confidence.score),
                        comp.confidence.level,
                        comp.status,
                        comp.calibration_version,
                    ])?;
                }
            }
        }

        tx.commit()?;
        Ok(())
    }

    pub fn insert_app_samples(&self, samples: &[AppEnergySample]) -> rusqlite::Result<()> {
        if samples.is_empty() {
            return Ok(());
        }
        let _g = self.write_lock.lock().unwrap();
        let mut conn = self.open_conn()?;
        let tx = conn.transaction()?;
        {
            let mut stmt = tx.prepare_cached(
                "INSERT INTO app_energy_samples (
                    timestamp_utc, timestamp_unix_ms, process_name, pid,
                    cpu_percent, gpu_percent, disk_bytes_per_sec, memory_mb,
                    attributed_watts, energy_wh
                ) VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10);",
            )?;
            for s in samples {
                let ts_ms = parse_utc_ms(&s.timestamp_utc).unwrap_or_else(|| Utc::now().timestamp_millis());
                stmt.execute(params![
                    s.timestamp_utc,
                    ts_ms,
                    s.process_name,
                    s.pid,
                    sanitize_real(s.cpu_percent),
                    sanitize_real(s.gpu_percent),
                    sanitize_real(s.disk_bytes_per_sec),
                    sanitize_real(s.memory_mb),
                    sanitize_real(s.attributed_watts),
                    sanitize_real(s.energy_wh),
                ])?;
            }
        }
        tx.commit()?;
        Ok(())
    }

    pub fn get_summary(&self, from_ms: i64, to_ms: i64) -> rusqlite::Result<PeriodSummary> {
        let conn = self.open_conn()?;
        let wm = read_watermark(&conn, ROLLUP_WATERMARK_KEY);
        let mut total_wh = 0.0f64;
        let mut weighted_watts = 0.0f64;
        let mut total_count = 0i64;
        let mut peak_watts = 0.0f64;
        let mut total_cost = 0.0f64;

        let raw_from = from_ms.max(wm + 1);
        if raw_from <= to_ms {
            let (wh, wsum, cnt, pk): (f64, f64, i64, f64) = conn.query_row(
                "SELECT COALESCE(SUM(delta_kwh * 1000.0), 0.0),
                        COALESCE(SUM(p_total_watts), 0.0),
                        COUNT(*),
                        COALESCE(MAX(p_total_watts), 0.0)
                 FROM samples_raw
                 WHERE timestamp_unix_ms >= ?1 AND timestamp_unix_ms <= ?2;",
                params![raw_from, to_ms],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
            )?;
            total_wh += wh;
            weighted_watts += wsum;
            total_count += cnt;
            peak_watts = peak_watts.max(pk);

            let mut cstmt = conn.prepare(
                "SELECT cost_vnd, COUNT(*) FROM samples_raw
                 WHERE timestamp_unix_ms >= ?1 AND timestamp_unix_ms <= ?2 AND cost_vnd != '0'
                 GROUP BY cost_vnd;",
            )?;
            let rows = cstmt.query_map(params![raw_from, to_ms], |r| {
                Ok((r.get::<_, String>(0)?, r.get::<_, i64>(1)?))
            })?;
            for row in rows.flatten() {
                total_cost += parse_f64(&row.0) * (row.1 as f64);
            }
        }

        for table in ["rollups_minute", "rollups_hour", "rollups_day"] {
            let sql = format!(
                "SELECT COALESCE(SUM(energy_wh), 0.0),
                        COALESCE(SUM(avg_watts * sample_count), 0.0),
                        COALESCE(SUM(sample_count), 0),
                        COALESCE(MAX(max_watts), 0.0)
                 FROM {table}
                 WHERE bucket_start_unix_ms >= ?1 AND bucket_start_unix_ms <= ?2;"
            );
            let (wh, wsum, cnt, pk): (f64, f64, i64, f64) =
                conn.query_row(&sql, params![from_ms, to_ms], |r| {
                    Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?))
                })?;
            total_wh += wh;
            weighted_watts += wsum;
            total_count += cnt;
            peak_watts = peak_watts.max(pk);

            let csql = format!(
                "SELECT cost_vnd, COUNT(*) FROM {table}
                 WHERE bucket_start_unix_ms >= ?1 AND bucket_start_unix_ms <= ?2 AND cost_vnd != '0'
                 GROUP BY cost_vnd;"
            );
            let mut cstmt = conn.prepare(&csql)?;
            let rows = cstmt.query_map(params![from_ms, to_ms], |r| {
                Ok((r.get::<_, String>(0)?, r.get::<_, i64>(1)?))
            })?;
            for row in rows.flatten() {
                total_cost += parse_f64(&row.0) * (row.1 as f64);
            }
        }

        let avg = if total_count > 0 {
            weighted_watts / (total_count as f64)
        } else {
            0.0
        };
        Ok(PeriodSummary {
            total_energy_kwh: total_wh / 1000.0,
            total_cost_vnd: total_cost,
            avg_watts: avg,
            peak_watts,
        })
    }

    pub fn get_daily_energy_slices(
        &self,
        start_date: NaiveDate,
        end_date: NaiveDate,
    ) -> rusqlite::Result<Vec<DailyEnergySlice>> {
        let from_ms = vietnam_date_start_utc_ms(start_date);
        let to_ms = vietnam_date_start_utc_ms(end_date.succ_opt().unwrap_or(end_date)) - 1;

        let mut daily: BTreeMap<NaiveDate, f64> = BTreeMap::new();
        let mut d = start_date;
        while d <= end_date {
            daily.insert(d, 0.0);
            let Some(next) = d.succ_opt() else { break };
            d = next;
        }

        let conn = self.open_conn()?;
        let wm = read_watermark(&conn, ROLLUP_WATERMARK_KEY);
        let raw_from = from_ms.max(wm + 1);

        let sources: &[(&str, &str, &str, i64)] = &[
            ("samples_raw", "timestamp_unix_ms", "delta_kwh", raw_from),
            ("rollups_minute", "bucket_start_unix_ms", "energy_wh / 1000.0", from_ms),
            ("rollups_hour", "bucket_start_unix_ms", "energy_wh / 1000.0", from_ms),
            ("rollups_day", "bucket_start_unix_ms", "energy_wh / 1000.0", from_ms),
        ];

        for &(table, ts_col, expr, eff_from) in sources {
            if eff_from > to_ms {
                continue;
            }
            let sql = format!(
                "SELECT (({ts_col} + ?1) / 86400000) AS day_idx, COALESCE(SUM({expr}), 0.0)
                 FROM {table}
                 WHERE {ts_col} >= ?2 AND {ts_col} <= ?3
                 GROUP BY day_idx;"
            );
            let mut stmt = conn.prepare(&sql)?;
            let rows = stmt.query_map(params![VIETNAM_UTC_OFFSET_MS, eff_from, to_ms], |r| {
                Ok((r.get::<_, i64>(0)?, r.get::<_, f64>(1)?))
            })?;
            for (day_idx, kwh) in rows.flatten() {
                if let Some(dt) = DateTime::from_timestamp(day_idx * 86400, 0) {
                    let ld = dt.date_naive();
                    if let Some(slot) = daily.get_mut(&ld) {
                        *slot += kwh;
                    }
                }
            }
        }

        Ok(daily
            .into_iter()
            .map(|(date, pc_energy_kwh)| DailyEnergySlice { date, pc_energy_kwh })
            .collect())
    }

    pub fn get_telemetry_coverage(&self, from_ms: i64, to_ms: i64) -> rusqlite::Result<TelemetryCoverage> {
        let conn = self.open_conn()?;
        let wm = read_watermark(&conn, ROLLUP_WATERMARK_KEY);
        let raw_from = from_ms.max(wm + 1);

        let mut valid_hours = 0.0f64;
        let mut earliest_ms: Option<i64> = None;
        let mut active_days: BTreeSet<i64> = BTreeSet::new();

        let mut track_ts = |ts: i64| {
            earliest_ms = Some(match earliest_ms {
                Some(prev) => prev.min(ts),
                None => ts,
            });
        };

        if raw_from <= to_ms {
            let (hrs, min_ts): (f64, Option<i64>) = conn.query_row(
                "SELECT COALESCE(SUM(delta_time_seconds), 0.0) / 3600.0, MIN(timestamp_unix_ms)
                 FROM samples_raw
                 WHERE timestamp_unix_ms >= ?1 AND timestamp_unix_ms <= ?2
                   AND integration_method != ?3;",
                params![raw_from, to_ms, integration_method::GAP_SKIPPED],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )?;
            valid_hours += hrs;
            if let Some(ts) = min_ts {
                track_ts(ts);
            }

            let mut stmt = conn.prepare(
                "SELECT DISTINCT ((timestamp_unix_ms + ?1) / 86400000)
                 FROM samples_raw
                 WHERE timestamp_unix_ms >= ?2 AND timestamp_unix_ms <= ?3
                   AND integration_method != ?4;",
            )?;
            for d in stmt
                .query_map(
                    params![VIETNAM_UTC_OFFSET_MS, raw_from, to_ms, integration_method::GAP_SKIPPED],
                    |r| r.get::<_, i64>(0),
                )?
                .flatten()
            {
                active_days.insert(d);
            }
        }

        for &(table, h_per_bucket) in &[
            ("rollups_minute", 1.0 / 60.0),
            ("rollups_hour", 1.0),
            ("rollups_day", 24.0),
        ] {
            let sql = format!(
                "SELECT COUNT(*) * ?1, MIN(bucket_start_unix_ms)
                 FROM {table}
                 WHERE bucket_start_unix_ms >= ?2 AND bucket_start_unix_ms <= ?3 AND sample_count > 0;"
            );
            let (hrs, min_ts): (f64, Option<i64>) =
                conn.query_row(&sql, params![h_per_bucket, from_ms, to_ms], |r| {
                    Ok((r.get(0)?, r.get(1)?))
                })?;
            valid_hours += hrs;
            if let Some(ts) = min_ts {
                track_ts(ts);
            }

            let dsql = format!(
                "SELECT DISTINCT ((bucket_start_unix_ms + ?1) / 86400000)
                 FROM {table}
                 WHERE bucket_start_unix_ms >= ?2 AND bucket_start_unix_ms <= ?3 AND sample_count > 0;"
            );
            let mut stmt = conn.prepare(&dsql)?;
            for d in stmt
                .query_map(params![VIETNAM_UTC_OFFSET_MS, from_ms, to_ms], |r| {
                    r.get::<_, i64>(0)
                })?
                .flatten()
            {
                active_days.insert(d);
            }
        }

        Ok(TelemetryCoverage {
            valid_active_hours: valid_hours,
            valid_active_days: active_days.len() as i32,
            first_date_in_cycle: earliest_ms.map(vietnam_date_from_utc_ms),
        })
    }

    pub fn get_timeline(&self, query: &TimelineQuery) -> rusqlite::Result<TimelineSeriesResult> {
        let now_ms = Utc::now().timestamp_millis();
        let from_ms = parse_utc_ms(&query.from_utc).unwrap_or(now_ms - HOUR_MS);
        let to_ms = parse_utc_ms(&query.to_utc).unwrap_or(now_ms);
        let conn = self.open_conn()?;

        let mut buckets: Vec<RollupBucket> = Vec::new();
        if query.resolution == timeline_resolution::RAW {
            let mut stmt = conn.prepare(
                "SELECT timestamp_unix_ms, p_total_watts, delta_kwh, cost_vnd, tariff_version_id
                 FROM samples_raw
                 WHERE timestamp_unix_ms >= ?1 AND timestamp_unix_ms <= ?2
                 ORDER BY timestamp_unix_ms ASC;",
            )?;
            let rows = stmt.query_map(params![from_ms, to_ms], |r| {
                let ts_ms: i64 = r.get(0)?;
                let w: f64 = r.get(1)?;
                let wh: f64 = r.get::<_, f64>(2)? * 1000.0;
                let cost = parse_f64(&r.get::<_, String>(3)?);
                let tid: String = r.get(4)?;
                Ok(RollupBucket {
                    bucket_start_utc: unix_ms_to_rfc3339(ts_ms),
                    avg_watts: w,
                    min_watts: w,
                    max_watts: w,
                    energy_wh: wh,
                    cost_vnd: cost,
                    tariff_version_id: tid,
                    sample_count: 1,
                })
            })?;
            for b in rows.flatten() {
                buckets.push(b);
            }
        } else {
            let target_ms_size = match query.resolution {
                timeline_resolution::HOUR => HOUR_MS,
                timeline_resolution::DAY => DAY_MS,
                _ => MINUTE_MS,
            };
            let align_base = if from_ms % target_ms_size == 0 { 0 } else { from_ms };
            let align = |ts: i64| align_base + ((ts - align_base) / target_ms_size) * target_ms_size;

            let wm = read_watermark(&conn, ROLLUP_WATERMARK_KEY);
            let mut merged: BTreeMap<i64, BucketAcc> = BTreeMap::new();

            let tables: &[&str] = match query.resolution {
                timeline_resolution::DAY => &["rollups_day", "rollups_hour", "rollups_minute"],
                timeline_resolution::HOUR => &["rollups_hour", "rollups_minute"],
                _ => &["rollups_minute"],
            };

            for &table in tables {
                let sql = format!(
                    "SELECT bucket_start_unix_ms, avg_watts, min_watts, max_watts, energy_wh, cost_vnd, tariff_version_id, sample_count
                     FROM {table}
                     WHERE bucket_start_unix_ms >= ?1 AND bucket_start_unix_ms <= ?2
                     ORDER BY bucket_start_unix_ms ASC;"
                );
                let mut stmt = conn.prepare(&sql)?;
                let rows = stmt.query_map(params![from_ms, to_ms], |r| {
                    Ok((
                        r.get::<_, i64>(0)?,
                        r.get::<_, f64>(1)?,
                        r.get::<_, f64>(2)?,
                        r.get::<_, f64>(3)?,
                        r.get::<_, f64>(4)?,
                        parse_f64(&r.get::<_, String>(5)?),
                        r.get::<_, String>(6)?,
                        r.get::<_, i64>(7)?.max(1),
                    ))
                })?;
                for (ts, avg, min, max, wh, cost, tid, cnt) in rows.flatten() {
                    let b = align(ts);
                    if b < from_ms || b > to_ms {
                        continue;
                    }
                    merged
                        .entry(b)
                        .and_modify(|acc| acc.add(avg, min, max, wh, cost, &tid, cnt))
                        .or_insert_with(|| BucketAcc::new(b, avg, min, max, wh, cost, tid, cnt));
                }
            }

            let raw_from = from_ms.max(wm + 1);
            if raw_from <= to_ms {
                let mut stmt = conn.prepare(
                    "SELECT (?1 + ((timestamp_unix_ms - ?1) / ?2) * ?2) AS bms,
                            AVG(p_total_watts), MIN(p_total_watts), MAX(p_total_watts),
                            COALESCE(SUM(delta_kwh * 1000.0), 0.0),
                            MAX(tariff_version_id), COUNT(*)
                     FROM samples_raw
                     WHERE timestamp_unix_ms >= ?3 AND timestamp_unix_ms <= ?4
                     GROUP BY bms ORDER BY bms ASC;",
                )?;
                let rows = stmt.query_map(params![align_base, target_ms_size, raw_from, to_ms], |r| {
                    Ok((
                        r.get::<_, i64>(0)?,
                        r.get::<_, f64>(1)?,
                        r.get::<_, f64>(2)?,
                        r.get::<_, f64>(3)?,
                        r.get::<_, f64>(4)?,
                        r.get::<_, Option<String>>(5)?
                            .unwrap_or_else(|| DECISION_2892_VERSION_ID.to_string()),
                        r.get::<_, i64>(6)?.max(1),
                    ))
                })?;
                for (b, avg, min, max, wh, tid, cnt) in rows.flatten() {
                    merged
                        .entry(b)
                        .and_modify(|acc| acc.add(avg, min, max, wh, 0.0, &tid, cnt))
                        .or_insert_with(|| BucketAcc::new(b, avg, min, max, wh, 0.0, tid, cnt));
                }

                let mut cstmt = conn.prepare(
                    "SELECT (?1 + ((timestamp_unix_ms - ?1) / ?2) * ?2) AS bms, cost_vnd
                     FROM samples_raw
                     WHERE timestamp_unix_ms >= ?3 AND timestamp_unix_ms <= ?4 AND cost_vnd != '0';",
                )?;
                let crows = cstmt.query_map(params![align_base, target_ms_size, raw_from, to_ms], |r| {
                    Ok((r.get::<_, i64>(0)?, r.get::<_, String>(1)?))
                })?;
                for (b, cstr) in crows.flatten() {
                    if let Some(acc) = merged.get_mut(&b) {
                        acc.cost_vnd += parse_f64(&cstr);
                    }
                }
            }

            for acc in merged.into_values() {
                buckets.push(RollupBucket {
                    bucket_start_utc: unix_ms_to_rfc3339(acc.bucket_ms),
                    avg_watts: acc.avg_watts,
                    min_watts: acc.min_watts,
                    max_watts: acc.max_watts,
                    energy_wh: acc.energy_wh,
                    cost_vnd: acc.cost_vnd,
                    tariff_version_id: acc.tariff_id,
                    sample_count: acc.sample_count.min(i32::MAX as i64) as i32,
                });
            }
        }

        let gaps = query_gaps(&conn, from_ms, to_ms)?;

        let mut total_wh = 0.0f64;
        let mut weighted_w = 0.0f64;
        let mut total_samples = 0i64;
        let mut peak_w = 0.0f64;
        let mut total_cost = 0.0f64;

        for b in &buckets {
            let sc = b.sample_count.max(1) as i64;
            total_wh += b.energy_wh;
            weighted_w += b.avg_watts * (sc as f64);
            total_samples += sc;
            peak_w = peak_w.max(b.max_watts);
            total_cost += b.cost_vnd;
        }
        let avg_w = if total_samples > 0 {
            weighted_w / (total_samples as f64)
        } else {
            0.0
        };
        let reduced = downsample_buckets(buckets, query.max_points);

        Ok(TimelineSeriesResult {
            buckets: reduced,
            gaps,
            total_energy_kwh: total_wh / 1000.0,
            avg_watts: avg_w,
            peak_watts: peak_w,
            estimated_cost_vnd: total_cost,
        })
    }

    pub fn get_top_apps(&self, from_ms: i64, to_ms: i64, limit: usize) -> rusqlite::Result<Vec<AppEnergySample>> {
        let conn = self.open_conn()?;
        let mut map: HashMap<String, (String, i32, f64, f64, f64, f64, f64, f64, i64)> = HashMap::new();

        let min_raw_ts: Option<i64> = conn
            .query_row("SELECT MIN(timestamp_unix_ms) FROM app_energy_samples;", [], |r| r.get(0))
            .ok()
            .flatten();

        if min_raw_ts.is_some() && from_ms <= to_ms {
            let mut stmt = conn.prepare(
                "SELECT process_name, MAX(pid), AVG(cpu_percent), AVG(gpu_percent),
                        AVG(disk_bytes_per_sec), AVG(memory_mb), SUM(attributed_watts),
                        SUM(energy_wh), COUNT(*)
                 FROM app_energy_samples
                 WHERE timestamp_unix_ms >= ?1 AND timestamp_unix_ms <= ?2
                 GROUP BY process_name;",
            )?;
            let rows = stmt.query_map(params![from_ms, to_ms], |r| {
                let proc: String = r.get(0)?;
                let pid: i32 = r.get(1)?;
                let cpu: f64 = r.get(2)?;
                let gpu: f64 = r.get(3)?;
                let disk: f64 = r.get(4)?;
                let mem: f64 = r.get(5)?;
                let wsum: f64 = r.get(6)?;
                let wh: f64 = r.get(7)?;
                let cnt: i64 = r.get(8)?;
                Ok((proc, pid, cpu * cnt as f64, gpu * cnt as f64, disk * cnt as f64, mem * cnt as f64, wsum, wh, cnt))
            })?;
            for item in rows.flatten() {
                map.insert(item.0.to_ascii_lowercase(), item);
            }
        }

        let purged_ceiling = min_raw_ts.map_or(to_ms, |m| to_ms.min(m - 1));
        if from_ms <= purged_ceiling {
            let mut stmt = conn.prepare(
                "SELECT process_name, SUM(avg_watts * sample_count), SUM(energy_wh), SUM(sample_count)
                 FROM app_rollups_day
                 WHERE bucket_day_unix_ms >= ?1 AND (bucket_day_unix_ms + 86399999) <= ?2
                 GROUP BY process_name;",
            )?;
            let rows = stmt.query_map(params![from_ms, purged_ceiling], |r| {
                Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, f64>(1)?,
                    r.get::<_, f64>(2)?,
                    r.get::<_, i64>(3)?,
                ))
            })?;
            for (proc, wsum, wh, cnt) in rows.flatten() {
                let key = proc.to_ascii_lowercase();
                map.entry(key)
                    .and_modify(|e| {
                        e.6 += wsum;
                        e.7 += wh;
                        e.8 += cnt;
                    })
                    .or_insert((proc, 0, 0.0, 0.0, 0.0, 0.0, wsum, wh, cnt));
            }
        }

        let to_iso = unix_ms_to_rfc3339(to_ms);
        let mut list: Vec<AppEnergySample> = map
            .into_values()
            .map(|(proc, pid, cpu, gpu, disk, mem, wsum, wh, cnt)| {
                let n = cnt.max(1) as f64;
                AppEnergySample {
                    timestamp_utc: to_iso.clone(),
                    process_name: proc,
                    pid,
                    cpu_percent: cpu / n,
                    gpu_percent: gpu / n,
                    disk_bytes_per_sec: disk / n,
                    memory_mb: mem / n,
                    attributed_watts: wsum / n,
                    energy_wh: wh,
                }
            })
            .collect();

        list.sort_by(|a, b| {
            b.energy_wh
                .partial_cmp(&a.energy_wh)
                .unwrap_or(std::cmp::Ordering::Equal)
                .then_with(|| {
                    b.attributed_watts
                        .partial_cmp(&a.attributed_watts)
                        .unwrap_or(std::cmp::Ordering::Equal)
                })
        });
        list.truncate(limit.max(1));
        Ok(list)
    }

    pub fn materialize_incremental_rollups(&self, now_ms: i64) -> rusqlite::Result<()> {
        let up_to_ms = floor_bucket(now_ms, MINUTE_MS) - 1;
        let _g = self.write_lock.lock().unwrap();
        let mut conn = self.open_conn()?;
        let tx = conn.transaction()?;
        materialize_raw_and_components(&tx, up_to_ms)?;
        materialize_app_samples(&tx, up_to_ms)?;
        tx.commit()?;
        Ok(())
    }

    pub fn run_retention_and_rollup(&self, now_ms: i64, settings: &AppSettings) -> rusqlite::Result<()> {
        let raw_cutoff = now_ms - (settings.raw_retention_days.max(1) as i64) * DAY_MS;
        let app_cutoff = now_ms - (settings.app_retention_days.max(1) as i64) * DAY_MS;
        let min_cutoff = now_ms - (settings.minute_retention_days.max(1) as i64) * DAY_MS;
        let hr_cutoff = now_ms - (settings.hour_retention_days.max(1) as i64) * DAY_MS;
        let up_to_ms = (raw_cutoff - 1).max(floor_bucket(now_ms, MINUTE_MS) - 1);
        let app_up_to = (app_cutoff - 1).max(floor_bucket(now_ms, MINUTE_MS) - 1);

        let _g = self.write_lock.lock().unwrap();
        let mut conn = self.open_conn()?;
        let tx = conn.transaction()?;
        materialize_raw_and_components(&tx, up_to_ms)?;
        tx.execute(
            "DELETE FROM component_samples_raw WHERE sample_id IN (SELECT id FROM samples_raw WHERE timestamp_unix_ms < ?1);",
            params![raw_cutoff],
        )?;
        tx.execute(
            "DELETE FROM samples_raw WHERE timestamp_unix_ms < ?1;",
            params![raw_cutoff],
        )?;
        materialize_app_samples(&tx, app_up_to)?;
        let full_day_app_cutoff = floor_bucket(app_cutoff, DAY_MS);
        tx.execute(
            "DELETE FROM app_energy_samples WHERE timestamp_unix_ms < ?1;",
            params![full_day_app_cutoff],
        )?;
        rollup_bucket_table(&tx, "rollups_minute", "rollups_hour", min_cutoff, HOUR_MS)?;
        rollup_bucket_table(&tx, "rollups_hour", "rollups_day", hr_cutoff, DAY_MS)?;
        tx.commit()?;
        Ok(())
    }

    pub fn checkpoint_wal(&self, truncate: bool) -> rusqlite::Result<()> {
        let _g = self.write_lock.lock().unwrap();
        let conn = self.open_conn()?;
        if truncate {
            let _ = conn.execute_batch("PRAGMA wal_checkpoint(TRUNCATE); PRAGMA shrink_memory;");
        } else {
            let _ = conn.execute_batch("PRAGMA wal_checkpoint(PASSIVE); PRAGMA shrink_memory;");
        }
        Ok(())
    }

    pub fn compact_database(&self) -> rusqlite::Result<(u64, u64, bool)> {
        let _g = self.write_lock.lock().unwrap();
        let before = self.total_db_bytes();
        let conn = self.open_conn()?;
        let _ = conn.execute_batch("PRAGMA wal_checkpoint(TRUNCATE);");
        let page_count: i64 = conn.query_row("PRAGMA page_count;", [], |r| r.get(0)).unwrap_or(0);
        let freelist: i64 = conn.query_row("PRAGMA freelist_count;", [], |r| r.get(0)).unwrap_or(0);
        let auto_vac: i64 = conn.query_row("PRAGMA auto_vacuum;", [], |r| r.get(0)).unwrap_or(0);

        let mut ran_vac = false;
        if freelist > 4096 || (page_count > 1024 && freelist * 4 >= page_count) {
            if auto_vac != 2 {
                let _ = conn.execute_batch("PRAGMA auto_vacuum = INCREMENTAL;");
            }
            conn.execute_batch("VACUUM; PRAGMA wal_checkpoint(TRUNCATE);")?;
            ran_vac = true;
        } else if auto_vac == 2 && freelist > 0 {
            let _ = conn.execute_batch("PRAGMA incremental_vacuum(2000);");
        }
        let _ = conn.execute_batch("PRAGMA shrink_memory;");
        let after = self.total_db_bytes();
        Ok((before, after, ran_vac))
    }

    pub fn backup_database(&self, dest_path: &Path) -> rusqlite::Result<()> {
        let _g = self.write_lock.lock().unwrap();
        if let Some(parent) = dest_path.parent() {
            let _ = fs::create_dir_all(parent);
        }
        let src = self.open_conn()?;
        let mut dst = Connection::open(dest_path)?;
        let backup = Backup::new(&src, &mut dst)?;
        backup.run_to_completion(100, Duration::from_millis(5), None)?;
        Ok(())
    }

    pub fn total_db_bytes(&self) -> u64 {
        let base = self.db_path.to_string_lossy();
        let mut total = 0u64;
        for p in [
            self.db_path.clone(),
            PathBuf::from(format!("{base}-wal")),
            PathBuf::from(format!("{base}-shm")),
        ] {
            if let Ok(m) = fs::metadata(p) {
                total += m.len();
            }
        }
        total
    }
}

fn apply_pragmas(conn: &Connection) -> rusqlite::Result<()> {
    conn.execute_batch(
        "PRAGMA journal_mode=WAL;
         PRAGMA synchronous=NORMAL;
         PRAGMA temp_store=MEMORY;
         PRAGMA busy_timeout=5000;
         PRAGMA foreign_keys=ON;
         PRAGMA cache_size=-2000;
         PRAGMA mmap_size=0;
         PRAGMA wal_autocheckpoint=1000;
         PRAGMA journal_size_limit=8388608;",
    )
}

fn apply_migrations(conn: &Connection) -> rusqlite::Result<()> {
    conn.execute(
        "CREATE TABLE IF NOT EXISTS schema_migrations (
            version INTEGER PRIMARY KEY,
            applied_utc TEXT NOT NULL,
            description TEXT NOT NULL
        );",
        [],
    )?;
    let ver: i32 = conn
        .query_row("SELECT COALESCE(MAX(version), 0) FROM schema_migrations;", [], |r| r.get(0))
        .unwrap_or(0);

    if ver < 1 {
        let _ = conn.execute_batch("PRAGMA auto_vacuum = INCREMENTAL;");
        conn.execute_batch(
            "CREATE TABLE IF NOT EXISTS samples_raw (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                timestamp_utc TEXT NOT NULL,
                timestamp_unix_ms INTEGER NOT NULL,
                monotonic_ticks INTEGER NOT NULL,
                p_dc_watts REAL NOT NULL,
                p_pc_ac_watts REAL NOT NULL,
                p_psu_loss_watts REAL NOT NULL,
                p_monitors_watts REAL NOT NULL,
                p_external_watts REAL NOT NULL,
                p_total_watts REAL NOT NULL,
                psu_efficiency REAL NOT NULL,
                psu_load_fraction REAL NOT NULL,
                operating_mode INTEGER NOT NULL,
                overall_measurement_type INTEGER NOT NULL,
                confidence_score REAL NOT NULL,
                confidence_level INTEGER NOT NULL,
                delta_kwh REAL NOT NULL,
                delta_time_seconds REAL NOT NULL,
                integration_method INTEGER NOT NULL,
                cost_vnd TEXT NOT NULL,
                tariff_version_id TEXT NOT NULL,
                dedup_notes TEXT NULL,
                excluded_sensors TEXT NULL
            );
            CREATE TABLE IF NOT EXISTS component_samples_raw (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                sample_id INTEGER NOT NULL REFERENCES samples_raw(id) ON DELETE CASCADE,
                timestamp_unix_ms INTEGER NOT NULL,
                device_id TEXT NOT NULL,
                component_id TEXT NOT NULL,
                sensor_id TEXT NOT NULL,
                sensor_name TEXT NOT NULL,
                provider TEXT NOT NULL,
                category INTEGER NOT NULL,
                power_watts REAL NULL,
                apparent_power_va REAL NULL,
                power_factor REAL NULL,
                voltage_volts REAL NULL,
                current_amps REAL NULL,
                cumulative_energy_wh REAL NULL,
                energy_wh REAL NOT NULL,
                measurement_scope INTEGER NOT NULL,
                measurement_type INTEGER NOT NULL,
                confidence_score REAL NOT NULL,
                confidence_level INTEGER NOT NULL,
                status INTEGER NOT NULL,
                calibration_version TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS app_energy_samples (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                timestamp_utc TEXT NOT NULL,
                timestamp_unix_ms INTEGER NOT NULL,
                process_name TEXT NOT NULL,
                pid INTEGER NOT NULL,
                cpu_percent REAL NOT NULL,
                gpu_percent REAL NOT NULL,
                disk_bytes_per_sec REAL NOT NULL,
                memory_mb REAL NOT NULL,
                attributed_watts REAL NOT NULL,
                energy_wh REAL NOT NULL
            );
            CREATE TABLE IF NOT EXISTS energy_gaps (
                id TEXT PRIMARY KEY,
                start_utc TEXT NOT NULL,
                start_unix_ms INTEGER NOT NULL,
                end_utc TEXT NOT NULL,
                end_unix_ms INTEGER NOT NULL,
                reason INTEGER NOT NULL,
                unmeasured_estimate_flag INTEGER NOT NULL,
                note TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS rollups_minute (
                bucket_start_unix_ms INTEGER PRIMARY KEY,
                bucket_start_utc TEXT NOT NULL,
                avg_watts REAL NOT NULL,
                min_watts REAL NOT NULL,
                max_watts REAL NOT NULL,
                energy_wh REAL NOT NULL,
                cost_vnd TEXT NOT NULL,
                tariff_version_id TEXT NOT NULL,
                sample_count INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS rollups_hour (
                bucket_start_unix_ms INTEGER PRIMARY KEY,
                bucket_start_utc TEXT NOT NULL,
                avg_watts REAL NOT NULL,
                min_watts REAL NOT NULL,
                max_watts REAL NOT NULL,
                energy_wh REAL NOT NULL,
                cost_vnd TEXT NOT NULL,
                tariff_version_id TEXT NOT NULL,
                sample_count INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS rollups_day (
                bucket_start_unix_ms INTEGER PRIMARY KEY,
                bucket_start_utc TEXT NOT NULL,
                avg_watts REAL NOT NULL,
                min_watts REAL NOT NULL,
                max_watts REAL NOT NULL,
                energy_wh REAL NOT NULL,
                cost_vnd TEXT NOT NULL,
                tariff_version_id TEXT NOT NULL,
                sample_count INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS component_rollups_day (
                bucket_day_unix_ms INTEGER NOT NULL,
                bucket_day_utc TEXT NOT NULL,
                device_id TEXT NOT NULL,
                component_id TEXT NOT NULL,
                component_name TEXT NOT NULL,
                category INTEGER NOT NULL,
                avg_watts REAL NOT NULL,
                min_watts REAL NOT NULL,
                max_watts REAL NOT NULL,
                energy_wh REAL NOT NULL,
                sample_count INTEGER NOT NULL,
                PRIMARY KEY (bucket_day_unix_ms, device_id, component_id)
            );
            CREATE TABLE IF NOT EXISTS app_rollups_day (
                bucket_day_unix_ms INTEGER NOT NULL,
                bucket_day_utc TEXT NOT NULL,
                process_name TEXT NOT NULL,
                avg_watts REAL NOT NULL,
                peak_watts REAL NOT NULL,
                energy_wh REAL NOT NULL,
                sample_count INTEGER NOT NULL,
                PRIMARY KEY (bucket_day_unix_ms, process_name)
            );
            CREATE TABLE IF NOT EXISTS tariffs (
                version_id TEXT PRIMARY KEY,
                source_kind INTEGER NOT NULL,
                verified_from_official_web INTEGER NOT NULL,
                effective_from_utc TEXT NOT NULL,
                effective_from_unix_ms INTEGER NOT NULL,
                vat_rate TEXT NOT NULL,
                tiers_json TEXT NOT NULL,
                average_reference_rate_vnd TEXT NULL,
                source_url TEXT NOT NULL,
                content_sha256 TEXT NOT NULL,
                fetched_utc TEXT NOT NULL,
                decision_title TEXT NOT NULL,
                is_active INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS calibration_profiles (
                version TEXT PRIMARY KEY,
                updated_utc TEXT NOT NULL,
                profile_json TEXT NOT NULL,
                is_active INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS smart_meters (
                id TEXT PRIMARY KEY,
                provider_type INTEGER NOT NULL,
                plug_scope INTEGER NOT NULL,
                config_json TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS monitors (
                monitor_id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                min_watts REAL NOT NULL,
                max_watts REAL NOT NULL,
                standby_watts REAL NOT NULL,
                use_ddc_ci INTEGER NOT NULL,
                is_user_calibrated INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS external_devices (
                device_id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                watts REAL NOT NULL,
                is_always_on INTEGER NOT NULL,
                enabled INTEGER NOT NULL,
                category_label TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS budgets_alerts (
                id TEXT PRIMARY KEY,
                policy_json TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS settings_kv (
                key TEXT PRIMARY KEY,
                value_json TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_samples_raw_ts ON samples_raw(timestamp_unix_ms);
            CREATE INDEX IF NOT EXISTS ix_component_samples_sample_id ON component_samples_raw(sample_id);
            CREATE INDEX IF NOT EXISTS ix_component_samples_ts_dev ON component_samples_raw(timestamp_unix_ms, device_id, component_id);
            CREATE INDEX IF NOT EXISTS ix_app_energy_ts_proc ON app_energy_samples(timestamp_unix_ms, process_name);
            CREATE INDEX IF NOT EXISTS ix_energy_gaps_range ON energy_gaps(start_unix_ms, end_unix_ms);
            CREATE INDEX IF NOT EXISTS ix_rollups_minute_ts ON rollups_minute(bucket_start_unix_ms);
            CREATE INDEX IF NOT EXISTS ix_rollups_hour_ts ON rollups_hour(bucket_start_unix_ms);
            CREATE INDEX IF NOT EXISTS ix_rollups_day_ts ON rollups_day(bucket_start_unix_ms);
            CREATE INDEX IF NOT EXISTS ix_component_rollups_day_ts ON component_rollups_day(bucket_day_unix_ms);
            CREATE INDEX IF NOT EXISTS ix_app_rollups_day_ts ON app_rollups_day(bucket_day_unix_ms);
            CREATE INDEX IF NOT EXISTS ix_tariffs_active_eff ON tariffs(is_active, effective_from_unix_ms DESC);",
        )?;
        conn.execute(
            "INSERT INTO schema_migrations (version, applied_utc, description) VALUES (1, ?1, ?2);",
            params![format_utc_rfc3339(Utc::now()), "Initial WattScope SQLite WAL schema"],
        )?;
    }

    if ver < 2 {
        let now_iso = format_utc_rfc3339(Utc::now());
        conn.execute(
            "CREATE INDEX IF NOT EXISTS ix_samples_raw_method_ts ON samples_raw(integration_method, timestamp_unix_ms);",
            [],
        )?;
        for key in [ROLLUP_WATERMARK_KEY, APP_ROLLUP_WATERMARK_KEY] {
            conn.execute(
                "INSERT OR IGNORE INTO settings_kv (key, value_json, updated_utc) VALUES (?1, '0', ?2);",
                params![key, now_iso],
            )?;
        }
        conn.execute(
            "INSERT INTO schema_migrations (version, applied_utc, description) VALUES (2, ?1, ?2);",
            params![now_iso, "WattScope V2 migration"],
        )?;
    }

    let tariff_cnt: i64 = conn.query_row("SELECT COUNT(*) FROM tariffs;", [], |r| r.get(0)).unwrap_or(0);
    if tariff_cnt == 0 {
        let seed = create_decision_2892_seed();
        let eff_ms = parse_utc_ms(&seed.effective_from_utc).unwrap_or(0);
        let tiers_json = serde_json::to_string(&seed.tiers).unwrap_or_else(|_| "[]".into());
        conn.execute(
            "INSERT INTO tariffs (
                version_id, source_kind, verified_from_official_web, effective_from_utc,
                effective_from_unix_ms, vat_rate, tiers_json, average_reference_rate_vnd,
                source_url, content_sha256, fetched_utc, decision_title, is_active
            ) VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10,?11,?12,1);",
            params![
                seed.version_id,
                seed.source_kind,
                0,
                seed.effective_from_utc,
                eff_ms,
                format!("{}", seed.vat_rate),
                tiers_json,
                seed.average_reference_rate_vnd.map(|v| format!("{v}")),
                seed.source_url,
                seed.content_sha256,
                seed.fetched_utc,
                seed.decision_title,
            ],
        )?;
    }
    Ok(())
}

fn materialize_raw_and_components(tx: &Transaction<'_>, up_to_ms: i64) -> rusqlite::Result<()> {
    let wm = read_watermark(tx, ROLLUP_WATERMARK_KEY);
    if up_to_ms <= wm {
        return Ok(());
    }

    let mut max_ts = wm;
    let mut groups: HashMap<i64, BucketAcc> = HashMap::new();
    {
        let mut stmt = tx.prepare(
            "SELECT (timestamp_unix_ms - (timestamp_unix_ms % ?1)) AS bms,
                    AVG(p_total_watts), MIN(p_total_watts), MAX(p_total_watts),
                    COALESCE(SUM(delta_kwh * 1000.0), 0.0),
                    MAX(tariff_version_id), COUNT(*), MAX(timestamp_unix_ms)
             FROM samples_raw
             WHERE timestamp_unix_ms > ?2 AND timestamp_unix_ms <= ?3
             GROUP BY bms;",
        )?;
        let rows = stmt.query_map(params![MINUTE_MS, wm, up_to_ms], |r| {
            Ok((
                r.get::<_, i64>(0)?,
                r.get::<_, f64>(1)?,
                r.get::<_, f64>(2)?,
                r.get::<_, f64>(3)?,
                r.get::<_, f64>(4)?,
                r.get::<_, Option<String>>(5)?
                    .unwrap_or_else(|| DECISION_2892_VERSION_ID.to_string()),
                r.get::<_, i64>(6)?,
                r.get::<_, i64>(7)?,
            ))
        })?;
        for (bms, avg, min, max, wh, tid, cnt, mts) in rows.flatten() {
            if mts > max_ts {
                max_ts = mts;
            }
            groups.insert(bms, BucketAcc::new(bms, avg, min, max, wh, 0.0, tid, cnt));
        }
    }

    if groups.is_empty() {
        return Ok(());
    }

    {
        let mut cstmt = tx.prepare(
            "SELECT (timestamp_unix_ms - (timestamp_unix_ms % ?1)) AS bms, cost_vnd
             FROM samples_raw
             WHERE timestamp_unix_ms > ?2 AND timestamp_unix_ms <= ?3 AND cost_vnd != '0';",
        )?;
        let rows = cstmt.query_map(params![MINUTE_MS, wm, up_to_ms], |r| {
            Ok((r.get::<_, i64>(0)?, r.get::<_, String>(1)?))
        })?;
        for (bms, cstr) in rows.flatten() {
            if let Some(acc) = groups.get_mut(&bms) {
                acc.cost_vnd += parse_f64(&cstr);
            }
        }
    }

    for acc in groups.values() {
        upsert_bucket_row(tx, "rollups_minute", acc)?;
    }

    // Materialize component_samples_raw -> component_rollups_day
    let mut comp_rows: Vec<(i64, String, String, String, i32, f64, f64, f64, f64, i64)> = Vec::new();
    {
        let mut stmt = tx.prepare(
            "SELECT (c.timestamp_unix_ms - (c.timestamp_unix_ms % ?1)) AS day_ms,
                    c.device_id, c.component_id, MAX(c.sensor_name), MAX(c.category),
                    AVG(COALESCE(c.power_watts, 0.0)),
                    MIN(COALESCE(c.power_watts, 0.0)),
                    MAX(COALESCE(c.power_watts, 0.0)),
                    COALESCE(SUM(c.energy_wh), 0.0),
                    COUNT(*)
             FROM component_samples_raw c
             INNER JOIN samples_raw s ON s.id = c.sample_id
             WHERE s.timestamp_unix_ms > ?2 AND s.timestamp_unix_ms <= ?3
             GROUP BY day_ms, c.device_id, c.component_id;",
        )?;
        let rows = stmt.query_map(params![DAY_MS, wm, up_to_ms], |r| {
            Ok((
                r.get(0)?,
                r.get(1)?,
                r.get(2)?,
                r.get(3)?,
                r.get(4)?,
                r.get(5)?,
                r.get(6)?,
                r.get(7)?,
                r.get(8)?,
                r.get(9)?,
            ))
        })?;
        for r in rows.flatten() {
            comp_rows.push(r);
        }
    }

    for (day_ms, dev, comp, name, cat, avg, min, max, wh, cnt) in comp_rows {
        let existing: Option<(f64, f64, f64, f64, i64)> = tx
            .query_row(
                "SELECT avg_watts, min_watts, max_watts, energy_wh, sample_count
                 FROM component_rollups_day
                 WHERE bucket_day_unix_ms = ?1 AND device_id = ?2 AND component_id = ?3;",
                params![day_ms, dev, comp],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?)),
            )
            .optional()?;
        let (m_avg, m_min, m_max, m_wh, m_cnt) = if let Some((ea, emn, emx, ewh, ec)) = existing {
            let tc = ec + cnt;
            let ma = if tc > 0 {
                (ea * ec as f64 + avg * cnt as f64) / tc as f64
            } else {
                avg
            };
            (ma, emn.min(min), emx.max(max), ewh + wh, tc)
        } else {
            (avg, min, max, wh, cnt)
        };
        tx.execute(
            "INSERT INTO component_rollups_day (
                bucket_day_unix_ms, bucket_day_utc, device_id, component_id, component_name,
                category, avg_watts, min_watts, max_watts, energy_wh, sample_count
            ) VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10,?11)
            ON CONFLICT(bucket_day_unix_ms, device_id, component_id) DO UPDATE SET
                avg_watts=excluded.avg_watts, min_watts=excluded.min_watts,
                max_watts=excluded.max_watts, energy_wh=excluded.energy_wh,
                sample_count=excluded.sample_count;",
            params![
                day_ms,
                unix_ms_to_rfc3339(day_ms),
                dev,
                comp,
                name,
                cat,
                m_avg,
                m_min,
                m_max,
                m_wh,
                m_cnt
            ],
        )?;
    }

    upsert_setting_kv(
        tx,
        ROLLUP_WATERMARK_KEY,
        &max_ts.to_string(),
        &format_utc_rfc3339(Utc::now()),
    )?;

    // Prune materialized component_samples_raw older than 1 hour to prevent DB bloat
    let prune_cutoff = max_ts - HOUR_MS;
    if prune_cutoff > 0 {
        tx.execute(
            "DELETE FROM component_samples_raw WHERE timestamp_unix_ms <= ?1;",
            params![prune_cutoff],
        )?;
    }
    Ok(())
}

fn materialize_app_samples(tx: &Transaction<'_>, up_to_ms: i64) -> rusqlite::Result<()> {
    let wm = read_watermark(tx, APP_ROLLUP_WATERMARK_KEY);
    if up_to_ms <= wm {
        return Ok(());
    }

    let mut max_ts = wm;
    let mut rows_vec: Vec<(i64, String, f64, f64, f64, i64)> = Vec::new();
    {
        let mut stmt = tx.prepare(
            "SELECT (timestamp_unix_ms - (timestamp_unix_ms % ?1)) AS day_ms,
                    process_name, AVG(attributed_watts), MAX(attributed_watts),
                    COALESCE(SUM(energy_wh), 0.0), COUNT(*), MAX(timestamp_unix_ms)
             FROM app_energy_samples
             WHERE timestamp_unix_ms > ?2 AND timestamp_unix_ms <= ?3
             GROUP BY day_ms, process_name;",
        )?;
        let rows = stmt.query_map(params![DAY_MS, wm, up_to_ms], |r| {
            Ok((
                r.get::<_, i64>(0)?,
                r.get::<_, String>(1)?,
                r.get::<_, f64>(2)?,
                r.get::<_, f64>(3)?,
                r.get::<_, f64>(4)?,
                r.get::<_, i64>(5)?,
                r.get::<_, i64>(6)?,
            ))
        })?;
        for (day_ms, proc, avg, pk, wh, cnt, mts) in rows.flatten() {
            if mts > max_ts {
                max_ts = mts;
            }
            rows_vec.push((day_ms, proc, avg, pk, wh, cnt));
        }
    }
    if rows_vec.is_empty() {
        return Ok(());
    }

    for (day_ms, proc, avg, pk, wh, cnt) in rows_vec {
        let existing: Option<(f64, f64, f64, i64)> = tx
            .query_row(
                "SELECT avg_watts, peak_watts, energy_wh, sample_count
                 FROM app_rollups_day WHERE bucket_day_unix_ms = ?1 AND process_name = ?2;",
                params![day_ms, proc],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
            )
            .optional()?;
        let (m_avg, m_pk, m_wh, m_cnt) = if let Some((ea, epk, ewh, ec)) = existing {
            let tc = ec + cnt;
            let ma = if tc > 0 {
                (ea * ec as f64 + avg * cnt as f64) / tc as f64
            } else {
                avg
            };
            (ma, epk.max(pk), ewh + wh, tc)
        } else {
            (avg, pk, wh, cnt)
        };
        tx.execute(
            "INSERT INTO app_rollups_day (
                bucket_day_unix_ms, bucket_day_utc, process_name, avg_watts, peak_watts, energy_wh, sample_count
            ) VALUES (?1,?2,?3,?4,?5,?6,?7)
            ON CONFLICT(bucket_day_unix_ms, process_name) DO UPDATE SET
                avg_watts=excluded.avg_watts, peak_watts=excluded.peak_watts,
                energy_wh=excluded.energy_wh, sample_count=excluded.sample_count;",
            params![day_ms, unix_ms_to_rfc3339(day_ms), proc, m_avg, m_pk, m_wh, m_cnt],
        )?;
    }

    upsert_setting_kv(
        tx,
        APP_ROLLUP_WATERMARK_KEY,
        &max_ts.to_string(),
        &format_utc_rfc3339(Utc::now()),
    )?;
    Ok(())
}

fn rollup_bucket_table(
    tx: &Transaction<'_>,
    src_table: &str,
    dst_table: &str,
    cutoff_ms: i64,
    target_bucket_ms: i64,
) -> rusqlite::Result<()> {
    let mut groups: HashMap<i64, BucketAcc> = HashMap::new();
    {
        let sql = format!(
            "SELECT bucket_start_unix_ms, avg_watts, min_watts, max_watts, energy_wh, cost_vnd, tariff_version_id, sample_count
             FROM {src_table} WHERE bucket_start_unix_ms < ?1;"
        );
        let mut stmt = tx.prepare(&sql)?;
        let rows = stmt.query_map(params![cutoff_ms], |r| {
            Ok((
                r.get::<_, i64>(0)?,
                r.get::<_, f64>(1)?,
                r.get::<_, f64>(2)?,
                r.get::<_, f64>(3)?,
                r.get::<_, f64>(4)?,
                parse_f64(&r.get::<_, String>(5)?),
                r.get::<_, String>(6)?,
                r.get::<_, i64>(7)?,
            ))
        })?;
        for (bms, avg, min, max, wh, cost, tid, cnt) in rows.flatten() {
            let dst_b = floor_bucket(bms, target_bucket_ms);
            groups
                .entry(dst_b)
                .and_modify(|acc| acc.add(avg, min, max, wh, cost, &tid, cnt))
                .or_insert_with(|| BucketAcc::new(dst_b, avg, min, max, wh, cost, tid, cnt));
        }
    }
    if groups.is_empty() {
        return Ok(());
    }
    for acc in groups.values() {
        upsert_bucket_row(tx, dst_table, acc)?;
    }
    let del = format!("DELETE FROM {src_table} WHERE bucket_start_unix_ms < ?1;");
    tx.execute(&del, params![cutoff_ms])?;
    Ok(())
}

fn upsert_bucket_row(tx: &Transaction<'_>, table: &str, acc: &BucketAcc) -> rusqlite::Result<()> {
    let sel = format!(
        "SELECT avg_watts, min_watts, max_watts, energy_wh, cost_vnd, sample_count
         FROM {table} WHERE bucket_start_unix_ms = ?1;"
    );
    let existing: Option<(f64, f64, f64, f64, String, i64)> = tx
        .query_row(&sel, params![acc.bucket_ms], |r| {
            Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?, r.get(5)?))
        })
        .optional()?;
    let (m_avg, m_min, m_max, m_wh, m_cost, m_cnt) =
        if let Some((ea, emn, emx, ewh, ecstr, ec)) = existing {
            let tc = ec + acc.sample_count;
            let ma = if tc > 0 {
                (ea * ec as f64 + acc.avg_watts * acc.sample_count as f64) / tc as f64
            } else {
                acc.avg_watts
            };
            (
                ma,
                emn.min(acc.min_watts),
                emx.max(acc.max_watts),
                ewh + acc.energy_wh,
                parse_f64(&ecstr) + acc.cost_vnd,
                tc,
            )
        } else {
            (
                acc.avg_watts,
                acc.min_watts,
                acc.max_watts,
                acc.energy_wh,
                acc.cost_vnd,
                acc.sample_count,
            )
        };
    let ins = format!(
        "INSERT INTO {table} (
            bucket_start_unix_ms, bucket_start_utc, avg_watts, min_watts, max_watts,
            energy_wh, cost_vnd, tariff_version_id, sample_count
        ) VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9)
        ON CONFLICT(bucket_start_unix_ms) DO UPDATE SET
            avg_watts=excluded.avg_watts, min_watts=excluded.min_watts,
            max_watts=excluded.max_watts, energy_wh=excluded.energy_wh,
            cost_vnd=excluded.cost_vnd, tariff_version_id=excluded.tariff_version_id,
            sample_count=excluded.sample_count;"
    );
    let cost_text = if m_cost == 0.0 || !m_cost.is_finite() {
        "0".to_string()
    } else {
        format!("{m_cost:.6}")
    };
    tx.execute(
        &ins,
        params![
            acc.bucket_ms,
            unix_ms_to_rfc3339(acc.bucket_ms),
            m_avg,
            m_min,
            m_max,
            m_wh,
            cost_text,
            acc.tariff_id,
            m_cnt
        ],
    )?;
    Ok(())
}

fn query_gaps(conn: &Connection, from_ms: i64, to_ms: i64) -> rusqlite::Result<Vec<EnergyGapRecord>> {
    let mut stmt = conn.prepare(
        "SELECT id, start_utc, end_utc, reason, unmeasured_estimate_flag, note
         FROM energy_gaps
         WHERE end_unix_ms >= ?1 AND start_unix_ms <= ?2
         ORDER BY start_unix_ms ASC;",
    )?;
    let rows = stmt.query_map(params![from_ms, to_ms], |r| {
        Ok(EnergyGapRecord {
            id: r.get(0)?,
            start_utc: r.get(1)?,
            end_utc: r.get(2)?,
            reason: r.get(3)?,
            unmeasured_estimate_flag: r.get::<_, i32>(4)? != 0,
            note: r.get(5)?,
        })
    })?;
    Ok(rows.flatten().collect())
}

fn read_watermark(conn: &Connection, key: &str) -> i64 {
    conn.query_row(
        "SELECT value_json FROM settings_kv WHERE key = ?1 LIMIT 1;",
        params![key],
        |r| r.get::<_, String>(0),
    )
    .ok()
    .and_then(|s| s.trim().parse::<i64>().ok())
    .unwrap_or(0)
}

fn upsert_setting_kv(tx: &Transaction<'_>, key: &str, val: &str, updated_utc: &str) -> rusqlite::Result<()> {
    tx.execute(
        "INSERT INTO settings_kv (key, value_json, updated_utc) VALUES (?1, ?2, ?3)
         ON CONFLICT(key) DO UPDATE SET value_json=excluded.value_json, updated_utc=excluded.updated_utc;",
        params![key, val, updated_utc],
    )?;
    Ok(())
}

fn downsample_buckets(source: Vec<RollupBucket>, max_points: i32) -> Vec<RollupBucket> {
    if max_points <= 0 || source.len() <= max_points as usize {
        return source;
    }
    let group_size = ((source.len() as f64) / (max_points as f64)).ceil() as usize;
    let mut out = Vec::with_capacity(max_points as usize);
    for chunk in source.chunks(group_size.max(1)) {
        let first = &chunk[0];
        let mut wsum = 0.0;
        let mut samples = 0i64;
        let mut min_w = f64::INFINITY;
        let mut max_w = f64::NEG_INFINITY;
        let mut wh = 0.0;
        let mut cost = 0.0;
        for b in chunk {
            let sc = b.sample_count.max(1) as i64;
            wsum += b.avg_watts * sc as f64;
            samples += sc;
            min_w = min_w.min(b.min_watts);
            max_w = max_w.max(b.max_watts);
            wh += b.energy_wh;
            cost += b.cost_vnd;
        }
        out.push(RollupBucket {
            bucket_start_utc: first.bucket_start_utc.clone(),
            avg_watts: if samples > 0 { wsum / samples as f64 } else { first.avg_watts },
            min_watts: min_w,
            max_watts: max_w,
            energy_wh: wh,
            cost_vnd: cost,
            tariff_version_id: first.tariff_version_id.clone(),
            sample_count: samples.min(i32::MAX as i64) as i32,
        });
    }
    out
}

struct BucketAcc {
    bucket_ms: i64,
    avg_watts: f64,
    min_watts: f64,
    max_watts: f64,
    energy_wh: f64,
    cost_vnd: f64,
    tariff_id: String,
    sample_count: i64,
}

impl BucketAcc {
    #[allow(clippy::too_many_arguments)]
    fn new(b: i64, avg: f64, min: f64, max: f64, wh: f64, cost: f64, tid: String, cnt: i64) -> Self {
        Self {
            bucket_ms: b,
            avg_watts: avg,
            min_watts: min,
            max_watts: max,
            energy_wh: wh,
            cost_vnd: cost,
            tariff_id: tid,
            sample_count: cnt,
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn add(&mut self, avg: f64, min: f64, max: f64, wh: f64, cost: f64, tid: &str, cnt: i64) {
        let total = self.sample_count + cnt;
        self.avg_watts = if total > 0 {
            (self.avg_watts * self.sample_count as f64 + avg * cnt as f64) / total as f64
        } else {
            avg
        };
        self.min_watts = self.min_watts.min(min);
        self.max_watts = self.max_watts.max(max);
        self.energy_wh += wh;
        self.cost_vnd += cost;
        self.tariff_id = tid.to_string();
        self.sample_count = total;
    }
}

fn floor_bucket(ts_ms: i64, bucket_size: i64) -> i64 {
    ts_ms.div_euclid(bucket_size) * bucket_size
}

fn sanitize_real(v: f64) -> f64 {
    if v.is_finite() { v } else { 0.0 }
}

fn opt_real(v: Option<f64>) -> Option<f64> {
    v.filter(|x| x.is_finite())
}

fn parse_f64(s: &str) -> f64 {
    s.trim().parse::<f64>().unwrap_or(0.0)
}
