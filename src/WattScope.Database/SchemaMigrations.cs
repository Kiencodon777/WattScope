using System.Text.Json;
using Microsoft.Data.Sqlite;
using WattScope.Core.Constants;

namespace WattScope.Database;

internal static class SchemaMigrations
{
    public const int LatestVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task ApplyMigrationsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version INTEGER PRIMARY KEY,
                    applied_utc TEXT NOT NULL,
                    description TEXT NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var currentVersion = 0;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;";
            var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (result is not null && result != DBNull.Value)
            {
                currentVersion = Convert.ToInt32(result);
            }
        }

        if (currentVersion < 1)
        {
            await ApplyV1Async(connection, cancellationToken).ConfigureAwait(false);
        }

        await EnsureDefaultTariffSeededAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyV1Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS samples_raw (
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
                CREATE INDEX IF NOT EXISTS ix_tariffs_active_eff ON tariffs(is_active, effective_from_unix_ms DESC);
                """;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await using var migCmd = connection.CreateCommand();
            migCmd.Transaction = tx;
            migCmd.CommandText = """
                INSERT INTO schema_migrations (version, applied_utc, description)
                VALUES (@ver, @utc, @desc);
                """;
            migCmd.Parameters.AddWithValue("@ver", 1);
            migCmd.Parameters.AddWithValue("@utc", DateTimeOffset.UtcNow.ToString("O"));
            migCmd.Parameters.AddWithValue("@desc", "Initial WattScope SQLite WAL telemetry, rollup, tariff, and configuration schema");
            await migCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task EnsureDefaultTariffSeededAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var countCmd = connection.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*) FROM tariffs;";
        var count = Convert.ToInt64(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        if (count > 0)
        {
            return;
        }

        var seed = EvnReferenceSeeds.CreateDecision2892ReferenceSeed();
        await using var insCmd = connection.CreateCommand();
        insCmd.CommandText = """
            INSERT INTO tariffs (
                version_id, source_kind, verified_from_official_web, effective_from_utc,
                effective_from_unix_ms, vat_rate, tiers_json, average_reference_rate_vnd,
                source_url, content_sha256, fetched_utc, decision_title, is_active
            ) VALUES (
                @version_id, @source_kind, @verified, @eff_utc,
                @eff_ms, @vat_rate, @tiers_json, @avg_rate,
                @source_url, @sha, @fetched_utc, @title, 1
            );
            """;
        insCmd.Parameters.AddWithValue("@version_id", seed.VersionId);
        insCmd.Parameters.AddWithValue("@source_kind", (int)seed.SourceKind);
        insCmd.Parameters.AddWithValue("@verified", seed.VerifiedFromOfficialWeb ? 1 : 0);
        insCmd.Parameters.AddWithValue("@eff_utc", seed.EffectiveFromUtc.ToString("O"));
        insCmd.Parameters.AddWithValue("@eff_ms", seed.EffectiveFromUtc.ToUnixTimeMilliseconds());
        insCmd.Parameters.AddWithValue("@vat_rate", seed.VatRate.ToString(System.Globalization.CultureInfo.InvariantCulture));
        insCmd.Parameters.AddWithValue("@tiers_json", JsonSerializer.Serialize(seed.Tiers, JsonOptions));
        insCmd.Parameters.AddWithValue("@avg_rate", seed.AverageReferenceRateVnd?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
        insCmd.Parameters.AddWithValue("@source_url", seed.SourceUrl);
        insCmd.Parameters.AddWithValue("@sha", seed.ContentSha256);
        insCmd.Parameters.AddWithValue("@fetched_utc", seed.FetchedUtc.ToString("O"));
        insCmd.Parameters.AddWithValue("@title", seed.DecisionTitle);
        await insCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
