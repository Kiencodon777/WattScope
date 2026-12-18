using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Database;

public sealed class SqliteTelemetryDatabase : ITelemetryDatabase, IAsyncDisposable, IDisposable
{
    private const long MinuteMs = 60_000L;
    private const long HourMs = 3_600_000L;
    private const long DayMs = 86_400_000L;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly string _databasePath;
    private readonly string _backupDirectory;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private bool _disposed;

    public string DatabasePath => _databasePath;
    public string BackupDirectory => _backupDirectory;
    public DatabaseIntegrityReport? LastStartupIntegrityReport { get; private set; }

    public SqliteTelemetryDatabase(string? databasePath = null, string? backupDirectory = null)
    {
        _databasePath = Path.GetFullPath(databasePath ?? WattScopePaths.ResolveDatabasePath());
        var dbDir = Path.GetDirectoryName(_databasePath)
            ?? throw new InvalidOperationException($"Cannot resolve directory for database path '{_databasePath}'.");
        _backupDirectory = Path.GetFullPath(backupDirectory ?? Path.Combine(dbDir, "backups"));

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            DefaultTimeout = 5
        };
        _connectionString = builder.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
            Directory.CreateDirectory(_backupDirectory);

            if (File.Exists(_databasePath) && new FileInfo(_databasePath).Length > 0)
            {
                var check = await RunIntegrityCheckInternalAsync(_databasePath, cancellationToken).ConfigureAwait(false);
                if (!check.Passed)
                {
                    var restoredFrom = await TryAutoFallbackFromLatestBackupAsync(cancellationToken).ConfigureAwait(false);
                    if (restoredFrom is not null)
                    {
                        LastStartupIntegrityReport = new DatabaseIntegrityReport(
                            true,
                            $"Startup integrity check failed ({check.Detail}); automatically restored from backup.",
                            DateTimeOffset.UtcNow,
                            restoredFrom);
                    }
                    else
                    {
                        LastStartupIntegrityReport = check;
                        throw new InvalidDataException($"SQLite integrity check failed and no valid backup was available: {check.Detail}");
                    }
                }
                else
                {
                    LastStartupIntegrityReport = check;
                }
            }

            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await SchemaMigrations.ApplyMigrationsAsync(conn, cancellationToken).ConfigureAwait(false);

            LastStartupIntegrityReport ??= await RunIntegrityCheckOnConnectionAsync(conn, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<DatabaseIntegrityReport> RunIntegrityCheckAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await RunIntegrityCheckOnConnectionAsync(conn, cancellationToken).ConfigureAwait(false);
    }

    public async Task CheckpointWalAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await conn.CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task InsertSampleBatchAsync(
        IReadOnlyList<(PowerBreakdown Breakdown, EnergyDeltaResult Delta, decimal CostVnd, string TariffVersionId)> batch,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (batch.Count == 0)
        {
            return;
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var sampleCmd = conn.CreateCommand();
                sampleCmd.Transaction = tx;
                sampleCmd.CommandText = """
                    INSERT INTO samples_raw (
                        timestamp_utc, timestamp_unix_ms, monotonic_ticks,
                        p_dc_watts, p_pc_ac_watts, p_psu_loss_watts, p_monitors_watts, p_external_watts, p_total_watts,
                        psu_efficiency, psu_load_fraction, operating_mode, overall_measurement_type,
                        confidence_score, confidence_level,
                        delta_kwh, delta_time_seconds, integration_method,
                        cost_vnd, tariff_version_id, dedup_notes, excluded_sensors
                    ) VALUES (
                        @ts_utc, @ts_ms, @ticks,
                        @p_dc, @p_pc_ac, @p_loss, @p_mon, @p_ext, @p_tot,
                        @psu_eff, @psu_load, @op_mode, @meas_type,
                        @conf_score, @conf_lvl,
                        @d_kwh, @d_sec, @int_method,
                        @cost_vnd, @tariff_id, @dedup, @excluded
                    );
                    SELECT last_insert_rowid();
                    """;

                var pTsUtc = sampleCmd.Parameters.Add("@ts_utc", SqliteType.Text);
                var pTsMs = sampleCmd.Parameters.Add("@ts_ms", SqliteType.Integer);
                var pTicks = sampleCmd.Parameters.Add("@ticks", SqliteType.Integer);
                var pDc = sampleCmd.Parameters.Add("@p_dc", SqliteType.Real);
                var pPcAc = sampleCmd.Parameters.Add("@p_pc_ac", SqliteType.Real);
                var pLoss = sampleCmd.Parameters.Add("@p_loss", SqliteType.Real);
                var pMon = sampleCmd.Parameters.Add("@p_mon", SqliteType.Real);
                var pExt = sampleCmd.Parameters.Add("@p_ext", SqliteType.Real);
                var pTot = sampleCmd.Parameters.Add("@p_tot", SqliteType.Real);
                var pEff = sampleCmd.Parameters.Add("@psu_eff", SqliteType.Real);
                var pLoad = sampleCmd.Parameters.Add("@psu_load", SqliteType.Real);
                var pOpMode = sampleCmd.Parameters.Add("@op_mode", SqliteType.Integer);
                var pMeasType = sampleCmd.Parameters.Add("@meas_type", SqliteType.Integer);
                var pConfScore = sampleCmd.Parameters.Add("@conf_score", SqliteType.Real);
                var pConfLvl = sampleCmd.Parameters.Add("@conf_lvl", SqliteType.Integer);
                var pDKwh = sampleCmd.Parameters.Add("@d_kwh", SqliteType.Real);
                var pDSec = sampleCmd.Parameters.Add("@d_sec", SqliteType.Real);
                var pIntMethod = sampleCmd.Parameters.Add("@int_method", SqliteType.Integer);
                var pCostVnd = sampleCmd.Parameters.Add("@cost_vnd", SqliteType.Text);
                var pTariffId = sampleCmd.Parameters.Add("@tariff_id", SqliteType.Text);
                var pDedup = sampleCmd.Parameters.Add("@dedup", SqliteType.Text);
                var pExcluded = sampleCmd.Parameters.Add("@excluded", SqliteType.Text);

                await using var compCmd = conn.CreateCommand();
                compCmd.Transaction = tx;
                compCmd.CommandText = """
                    INSERT INTO component_samples_raw (
                        sample_id, timestamp_unix_ms, device_id, component_id, sensor_id, sensor_name,
                        provider, category, power_watts, apparent_power_va, power_factor,
                        voltage_volts, current_amps, cumulative_energy_wh, energy_wh,
                        measurement_scope, measurement_type, confidence_score, confidence_level,
                        status, calibration_version
                    ) VALUES (
                        @sample_id, @ts_ms, @dev_id, @comp_id, @sens_id, @sens_name,
                        @provider, @category, @watts, @va, @pf,
                        @volts, @amps, @cum_wh, @energy_wh,
                        @scope, @mtype, @cscore, @clevel,
                        @status, @cal_ver
                    );
                    """;

                var cSampleId = compCmd.Parameters.Add("@sample_id", SqliteType.Integer);
                var cTsMs = compCmd.Parameters.Add("@ts_ms", SqliteType.Integer);
                var cDevId = compCmd.Parameters.Add("@dev_id", SqliteType.Text);
                var cCompId = compCmd.Parameters.Add("@comp_id", SqliteType.Text);
                var cSensId = compCmd.Parameters.Add("@sens_id", SqliteType.Text);
                var cSensName = compCmd.Parameters.Add("@sens_name", SqliteType.Text);
                var cProvider = compCmd.Parameters.Add("@provider", SqliteType.Text);
                var cCategory = compCmd.Parameters.Add("@category", SqliteType.Integer);
                var cWatts = compCmd.Parameters.Add("@watts", SqliteType.Real);
                var cVa = compCmd.Parameters.Add("@va", SqliteType.Real);
                var cPf = compCmd.Parameters.Add("@pf", SqliteType.Real);
                var cVolts = compCmd.Parameters.Add("@volts", SqliteType.Real);
                var cAmps = compCmd.Parameters.Add("@amps", SqliteType.Real);
                var cCumWh = compCmd.Parameters.Add("@cum_wh", SqliteType.Real);
                var cEnergyWh = compCmd.Parameters.Add("@energy_wh", SqliteType.Real);
                var cScope = compCmd.Parameters.Add("@scope", SqliteType.Integer);
                var cMType = compCmd.Parameters.Add("@mtype", SqliteType.Integer);
                var cCScore = compCmd.Parameters.Add("@cscore", SqliteType.Real);
                var cCLevel = compCmd.Parameters.Add("@clevel", SqliteType.Integer);
                var cStatus = compCmd.Parameters.Add("@status", SqliteType.Integer);
                var cCalVer = compCmd.Parameters.Add("@cal_ver", SqliteType.Text);

                foreach (var (breakdown, delta, costVnd, tariffVersionId) in batch)
                {
                    var tsMs = breakdown.TimestampUtc.ToUnixTimeMilliseconds();
                    pTsUtc.Value = breakdown.TimestampUtc.ToString("O");
                    pTsMs.Value = tsMs;
                    pTicks.Value = breakdown.MonotonicTicks;
                    pDc.Value = SanitizeReal(breakdown.PDcWatts);
                    pPcAc.Value = SanitizeReal(breakdown.PPcAcWatts);
                    pLoss.Value = SanitizeReal(breakdown.PPsuLossWatts);
                    pMon.Value = SanitizeReal(breakdown.PMonitorsWatts);
                    pExt.Value = SanitizeReal(breakdown.PExternalWatts);
                    pTot.Value = SanitizeReal(breakdown.PTotalWatts);
                    pEff.Value = SanitizeReal(breakdown.PsuEfficiency);
                    pLoad.Value = SanitizeReal(breakdown.PsuLoadFraction);
                    pOpMode.Value = (int)breakdown.OperatingMode;
                    pMeasType.Value = (int)breakdown.OverallMeasurementType;
                    pConfScore.Value = SanitizeReal(breakdown.OverallConfidence.Score);
                    pConfLvl.Value = (int)breakdown.OverallConfidence.Level;
                    pDKwh.Value = SanitizeReal(delta.DeltaKwh);
                    pDSec.Value = SanitizeReal(delta.DeltaTimeSeconds);
                    pIntMethod.Value = (int)delta.IntegrationMethod;
                    pCostVnd.Value = costVnd.ToString(CultureInfo.InvariantCulture);
                    pTariffId.Value = string.IsNullOrWhiteSpace(tariffVersionId) ? EvnReferenceSeeds.Decision2892VersionId : tariffVersionId;
                    pDedup.Value = breakdown.DeduplicationNotes.Count > 0
                        ? JsonSerializer.Serialize(breakdown.DeduplicationNotes, JsonOptions)
                        : DBNull.Value;
                    pExcluded.Value = breakdown.ExcludedSensorIds.Count > 0
                        ? JsonSerializer.Serialize(breakdown.ExcludedSensorIds, JsonOptions)
                        : DBNull.Value;

                    var sampleId = Convert.ToInt64(await sampleCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));

                    foreach (var comp in breakdown.ComponentSamples)
                    {
                        var compEnergyWh = 0.0;
                        if (delta.IntegrationMethod != IntegrationMethod.GapSkipped
                            && delta.DeltaTimeSeconds > 0
                            && comp.PowerWatts is double cw
                            && double.IsFinite(cw)
                            && cw >= 0)
                        {
                            compEnergyWh = cw * delta.DeltaTimeSeconds / 3600.0;
                        }

                        cSampleId.Value = sampleId;
                        cTsMs.Value = tsMs;
                        cDevId.Value = comp.DeviceId;
                        cCompId.Value = comp.ComponentId;
                        cSensId.Value = comp.SensorId;
                        cSensName.Value = comp.SensorName;
                        cProvider.Value = comp.Provider;
                        cCategory.Value = (int)comp.Category;
                        cWatts.Value = DbRealOrNull(comp.PowerWatts);
                        cVa.Value = DbRealOrNull(comp.ApparentPowerVa);
                        cPf.Value = DbRealOrNull(comp.PowerFactor);
                        cVolts.Value = DbRealOrNull(comp.VoltageVolts);
                        cAmps.Value = DbRealOrNull(comp.CurrentAmps);
                        cCumWh.Value = DbRealOrNull(comp.CumulativeEnergyWh);
                        cEnergyWh.Value = SanitizeReal(compEnergyWh);
                        cScope.Value = (int)comp.MeasurementScope;
                        cMType.Value = (int)comp.MeasurementType;
                        cCScore.Value = SanitizeReal(comp.Confidence.Score);
                        cCLevel.Value = (int)comp.Confidence.Level;
                        cStatus.Value = (int)comp.Status;
                        cCalVer.Value = comp.CalibrationVersion;

                        await compCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task InsertAppSamplesAsync(IReadOnlyList<AppEnergySample> samples, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (samples.Count == 0)
        {
            return;
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO app_energy_samples (
                        timestamp_utc, timestamp_unix_ms, process_name, pid,
                        cpu_percent, gpu_percent, disk_bytes_per_sec, memory_mb,
                        attributed_watts, energy_wh
                    ) VALUES (
                        @ts_utc, @ts_ms, @proc, @pid,
                        @cpu, @gpu, @disk, @mem,
                        @watts, @energy_wh
                    );
                    """;

                var pTsUtc = cmd.Parameters.Add("@ts_utc", SqliteType.Text);
                var pTsMs = cmd.Parameters.Add("@ts_ms", SqliteType.Integer);
                var pProc = cmd.Parameters.Add("@proc", SqliteType.Text);
                var pPid = cmd.Parameters.Add("@pid", SqliteType.Integer);
                var pCpu = cmd.Parameters.Add("@cpu", SqliteType.Real);
                var pGpu = cmd.Parameters.Add("@gpu", SqliteType.Real);
                var pDisk = cmd.Parameters.Add("@disk", SqliteType.Real);
                var pMem = cmd.Parameters.Add("@mem", SqliteType.Real);
                var pWatts = cmd.Parameters.Add("@watts", SqliteType.Real);
                var pEnergy = cmd.Parameters.Add("@energy_wh", SqliteType.Real);

                foreach (var s in samples)
                {
                    pTsUtc.Value = s.TimestampUtc.ToString("O");
                    pTsMs.Value = s.TimestampUtc.ToUnixTimeMilliseconds();
                    pProc.Value = s.ProcessName;
                    pPid.Value = s.Pid;
                    pCpu.Value = SanitizeReal(s.CpuPercent);
                    pGpu.Value = SanitizeReal(s.GpuPercent);
                    pDisk.Value = SanitizeReal(s.DiskBytesPerSec);
                    pMem.Value = SanitizeReal(s.MemoryMb);
                    pWatts.Value = SanitizeReal(s.AttributedWatts);
                    pEnergy.Value = SanitizeReal(s.EnergyWh);
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task RecordGapAsync(EnergyGapRecord gap, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO energy_gaps (
                    id, start_utc, start_unix_ms, end_utc, end_unix_ms,
                    reason, unmeasured_estimate_flag, note
                ) VALUES (
                    @id, @start_utc, @start_ms, @end_utc, @end_ms,
                    @reason, @est, @note
                );
                """;
            cmd.Parameters.AddWithValue("@id", gap.Id);
            cmd.Parameters.AddWithValue("@start_utc", gap.StartUtc.ToString("O"));
            cmd.Parameters.AddWithValue("@start_ms", gap.StartUtc.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@end_utc", gap.EndUtc.ToString("O"));
            cmd.Parameters.AddWithValue("@end_ms", gap.EndUtc.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@reason", (int)gap.Reason);
            cmd.Parameters.AddWithValue("@est", gap.UnmeasuredEstimateFlag ? 1 : 0);
            cmd.Parameters.AddWithValue("@note", gap.Note);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<DateTimeOffset?> GetLastSampleTimestampAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT MAX(ts) FROM (
                SELECT MAX(timestamp_unix_ms) AS ts FROM samples_raw
                UNION ALL
                SELECT MAX(bucket_start_unix_ms) AS ts FROM rollups_minute
            );
            """;
        var scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (scalar is null || scalar == DBNull.Value)
        {
            return null;
        }

        var ms = Convert.ToInt64(scalar);
        return DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }

    public async Task<TimelineSeriesResult> GetTimelineAsync(TimelineQuery query, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var fromMs = query.FromUtc.ToUnixTimeMilliseconds();
        var toMs = query.ToUtc.ToUnixTimeMilliseconds();

        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        var buckets = new List<RollupBucket>();

        if (query.Resolution == TimelineResolution.Raw)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT timestamp_unix_ms, p_total_watts, delta_kwh, cost_vnd, tariff_version_id
                FROM samples_raw
                WHERE timestamp_unix_ms >= @from_ms AND timestamp_unix_ms <= @to_ms
                ORDER BY timestamp_unix_ms ASC;
                """;
            cmd.Parameters.AddWithValue("@from_ms", fromMs);
            cmd.Parameters.AddWithValue("@to_ms", toMs);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var tsMs = reader.GetInt64(0);
                var watts = reader.GetDouble(1);
                var energyWh = reader.GetDouble(2) * 1000.0;
                var cost = ParseDecimal(reader.GetString(3));
                var tariffId = reader.GetString(4);
                buckets.Add(new RollupBucket(
                    DateTimeOffset.FromUnixTimeMilliseconds(tsMs),
                    watts,
                    watts,
                    watts,
                    energyWh,
                    cost,
                    tariffId,
                    1));
            }
        }
        else
        {
            var tableName = query.Resolution switch
            {
                TimelineResolution.Minute => "rollups_minute",
                TimelineResolution.Hour => "rollups_hour",
                TimelineResolution.Day => "rollups_day",
                _ => "rollups_minute"
            };

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT bucket_start_unix_ms, avg_watts, min_watts, max_watts, energy_wh, cost_vnd, tariff_version_id, sample_count
                FROM {tableName}
                WHERE bucket_start_unix_ms >= @from_ms AND bucket_start_unix_ms <= @to_ms
                ORDER BY bucket_start_unix_ms ASC;
                """;
            cmd.Parameters.AddWithValue("@from_ms", fromMs);
            cmd.Parameters.AddWithValue("@to_ms", toMs);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var tsMs = reader.GetInt64(0);
                buckets.Add(new RollupBucket(
                    DateTimeOffset.FromUnixTimeMilliseconds(tsMs),
                    reader.GetDouble(1),
                    reader.GetDouble(2),
                    reader.GetDouble(3),
                    reader.GetDouble(4),
                    ParseDecimal(reader.GetString(5)),
                    reader.GetString(6),
                    reader.GetInt32(7)));
            }
        }

        var gaps = await QueryGapsAsync(conn, fromMs, toMs, cancellationToken).ConfigureAwait(false);

        double totalEnergyWh = 0;
        double weightedWattSum = 0;
        long totalSamples = 0;
        double peakWatts = 0;
        decimal totalCostVnd = 0m;

        foreach (var b in buckets)
        {
            totalEnergyWh += b.EnergyWh;
            weightedWattSum += b.AvgWatts * Math.Max(1, b.SampleCount);
            totalSamples += Math.Max(1, b.SampleCount);
            if (b.MaxWatts > peakWatts)
            {
                peakWatts = b.MaxWatts;
            }
            totalCostVnd += b.CostVnd;
        }

        var avgWatts = totalSamples > 0 ? weightedWattSum / totalSamples : 0.0;
        var reduced = DownsampleBucketsForDisplay(buckets, query.MaxPoints);

        return new TimelineSeriesResult(
            reduced,
            gaps,
            totalEnergyWh / 1000.0,
            avgWatts,
            peakWatts,
            totalCostVnd);
    }

    public async Task<IReadOnlyList<AppEnergySample>> GetTopAppsAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var fromMs = fromUtc.ToUnixTimeMilliseconds();
        var toMs = toUtc.ToUnixTimeMilliseconds();
        var dayFromMs = FloorBucket(fromMs, DayMs);
        var dayToMs = FloorBucket(toMs, DayMs);

        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        var map = new Dictionary<string, AppAggregate>(StringComparer.OrdinalIgnoreCase);

        await using (var rawCmd = conn.CreateCommand())
        {
            rawCmd.CommandText = """
                SELECT process_name, MAX(pid), AVG(cpu_percent), AVG(gpu_percent), AVG(disk_bytes_per_sec),
                       AVG(memory_mb), SUM(attributed_watts), SUM(energy_wh), COUNT(*)
                FROM app_energy_samples
                WHERE timestamp_unix_ms >= @from_ms AND timestamp_unix_ms <= @to_ms
                GROUP BY process_name;
                """;
            rawCmd.Parameters.AddWithValue("@from_ms", fromMs);
            rawCmd.Parameters.AddWithValue("@to_ms", toMs);

            await using var reader = await rawCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var proc = reader.GetString(0);
                var pid = reader.GetInt32(1);
                var cpu = reader.GetDouble(2);
                var gpu = reader.GetDouble(3);
                var disk = reader.GetDouble(4);
                var mem = reader.GetDouble(5);
                var wattsSum = reader.GetDouble(6);
                var energyWh = reader.GetDouble(7);
                var count = reader.GetInt64(8);
                map[proc] = new AppAggregate(proc, pid, cpu * count, gpu * count, disk * count, mem * count, wattsSum, energyWh, count);
            }
        }

        await using (var dayCmd = conn.CreateCommand())
        {
            dayCmd.CommandText = """
                SELECT process_name, SUM(avg_watts * sample_count), SUM(energy_wh), SUM(sample_count)
                FROM app_rollups_day
                WHERE bucket_day_unix_ms >= @day_from AND bucket_day_unix_ms <= @day_to
                GROUP BY process_name;
                """;
            dayCmd.Parameters.AddWithValue("@day_from", dayFromMs);
            dayCmd.Parameters.AddWithValue("@day_to", dayToMs);

            await using var reader = await dayCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var proc = reader.GetString(0);
                var wattsSum = reader.GetDouble(1);
                var energyWh = reader.GetDouble(2);
                var count = reader.GetInt64(3);

                if (map.TryGetValue(proc, out var existing))
                {
                    existing.WattsSum += wattsSum;
                    existing.EnergyWh += energyWh;
                    existing.SampleCount += count;
                }
                else
                {
                    map[proc] = new AppAggregate(proc, 0, 0, 0, 0, 0, wattsSum, energyWh, count);
                }
            }
        }

        return map.Values
            .OrderByDescending(x => x.EnergyWh)
            .ThenByDescending(x => x.AverageWatts)
            .Take(Math.Max(1, limit))
            .Select(x => new AppEnergySample(
                toUtc,
                x.ProcessName,
                x.LastPid,
                x.SampleCount > 0 ? x.CpuSum / x.SampleCount : 0,
                x.SampleCount > 0 ? x.GpuSum / x.SampleCount : 0,
                x.SampleCount > 0 ? x.DiskSum / x.SampleCount : 0,
                x.SampleCount > 0 ? x.MemSum / x.SampleCount : 0,
                x.AverageWatts,
                x.EnergyWh))
            .ToList();
    }

    public async Task<TariffSchedule?> GetActiveTariffAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT version_id, source_kind, verified_from_official_web, effective_from_utc,
                   vat_rate, tiers_json, average_reference_rate_vnd, source_url,
                   content_sha256, fetched_utc, decision_title
            FROM tariffs
            WHERE is_active = 1
            ORDER BY effective_from_unix_ms DESC
            LIMIT 1;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadTariffSchedule(reader);
    }

    public async Task SaveTariffAsync(TariffSchedule schedule, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using (var deactivateCmd = conn.CreateCommand())
                {
                    deactivateCmd.Transaction = tx;
                    deactivateCmd.CommandText = "UPDATE tariffs SET is_active = 0 WHERE is_active = 1;";
                    await deactivateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var upsertCmd = conn.CreateCommand())
                {
                    upsertCmd.Transaction = tx;
                    upsertCmd.CommandText = """
                        INSERT INTO tariffs (
                            version_id, source_kind, verified_from_official_web, effective_from_utc,
                            effective_from_unix_ms, vat_rate, tiers_json, average_reference_rate_vnd,
                            source_url, content_sha256, fetched_utc, decision_title, is_active
                        ) VALUES (
                            @version_id, @source_kind, @verified, @eff_utc,
                            @eff_ms, @vat_rate, @tiers_json, @avg_rate,
                            @source_url, @sha, @fetched_utc, @title, 1
                        )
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
                            is_active = 1;
                        """;
                    upsertCmd.Parameters.AddWithValue("@version_id", schedule.VersionId);
                    upsertCmd.Parameters.AddWithValue("@source_kind", (int)schedule.SourceKind);
                    upsertCmd.Parameters.AddWithValue("@verified", schedule.VerifiedFromOfficialWeb ? 1 : 0);
                    upsertCmd.Parameters.AddWithValue("@eff_utc", schedule.EffectiveFromUtc.ToString("O"));
                    upsertCmd.Parameters.AddWithValue("@eff_ms", schedule.EffectiveFromUtc.ToUnixTimeMilliseconds());
                    upsertCmd.Parameters.AddWithValue("@vat_rate", schedule.VatRate.ToString(CultureInfo.InvariantCulture));
                    upsertCmd.Parameters.AddWithValue("@tiers_json", JsonSerializer.Serialize(schedule.Tiers, JsonOptions));
                    upsertCmd.Parameters.AddWithValue("@avg_rate", schedule.AverageReferenceRateVnd?.ToString(CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
                    upsertCmd.Parameters.AddWithValue("@source_url", schedule.SourceUrl);
                    upsertCmd.Parameters.AddWithValue("@sha", schedule.ContentSha256);
                    upsertCmd.Parameters.AddWithValue("@fetched_utc", schedule.FetchedUtc.ToString("O"));
                    upsertCmd.Parameters.AddWithValue("@title", schedule.DecisionTitle);
                    await upsertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<AppSettings> LoadSettingsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value_json FROM settings_kv WHERE key = 'app_settings' LIMIT 1;";
        var raw = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (raw is string json && !string.IsNullOrWhiteSpace(json))
        {
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded is not null)
            {
                return loaded;
            }
        }

        return new AppSettings();
    }

    public async Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var nowIso = DateTimeOffset.UtcNow.ToString("O");
                await UpsertSettingKvAsync(conn, tx, "app_settings", JsonSerializer.Serialize(settings, JsonOptions), nowIso, cancellationToken).ConfigureAwait(false);

                await using (var clearMonitors = conn.CreateCommand())
                {
                    clearMonitors.Transaction = tx;
                    clearMonitors.CommandText = "DELETE FROM monitors;";
                    await clearMonitors.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                foreach (var monitor in settings.PowerModel.Monitors)
                {
                    await using var monCmd = conn.CreateCommand();
                    monCmd.Transaction = tx;
                    monCmd.CommandText = """
                        INSERT INTO monitors (monitor_id, name, min_watts, max_watts, standby_watts, use_ddc_ci, is_user_calibrated)
                        VALUES (@id, @name, @minw, @maxw, @standby, @ddc, @cal);
                        """;
                    monCmd.Parameters.AddWithValue("@id", monitor.MonitorId);
                    monCmd.Parameters.AddWithValue("@name", monitor.Name);
                    monCmd.Parameters.AddWithValue("@minw", monitor.MinWatts);
                    monCmd.Parameters.AddWithValue("@maxw", monitor.MaxWatts);
                    monCmd.Parameters.AddWithValue("@standby", monitor.StandbyWatts);
                    monCmd.Parameters.AddWithValue("@ddc", monitor.UseDdcCi ? 1 : 0);
                    monCmd.Parameters.AddWithValue("@cal", monitor.IsUserCalibrated ? 1 : 0);
                    await monCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var clearExt = conn.CreateCommand())
                {
                    clearExt.Transaction = tx;
                    clearExt.CommandText = "DELETE FROM external_devices;";
                    await clearExt.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                foreach (var ext in settings.PowerModel.ExternalDevices)
                {
                    await using var extCmd = conn.CreateCommand();
                    extCmd.Transaction = tx;
                    extCmd.CommandText = """
                        INSERT INTO external_devices (device_id, name, watts, is_always_on, enabled, category_label)
                        VALUES (@id, @name, @watts, @always, @enabled, @cat);
                        """;
                    extCmd.Parameters.AddWithValue("@id", ext.DeviceId);
                    extCmd.Parameters.AddWithValue("@name", ext.Name);
                    extCmd.Parameters.AddWithValue("@watts", ext.Watts);
                    extCmd.Parameters.AddWithValue("@always", ext.IsAlwaysOn ? 1 : 0);
                    extCmd.Parameters.AddWithValue("@enabled", ext.Enabled ? 1 : 0);
                    extCmd.Parameters.AddWithValue("@cat", ext.CategoryLabel);
                    await extCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var smCmd = conn.CreateCommand())
                {
                    smCmd.Transaction = tx;
                    smCmd.CommandText = """
                        INSERT INTO smart_meters (id, provider_type, plug_scope, config_json, updated_utc)
                        VALUES ('primary', @ptype, @scope, @json, @utc)
                        ON CONFLICT(id) DO UPDATE SET
                            provider_type = excluded.provider_type,
                            plug_scope = excluded.plug_scope,
                            config_json = excluded.config_json,
                            updated_utc = excluded.updated_utc;
                        """;
                    smCmd.Parameters.AddWithValue("@ptype", (int)settings.SmartMeter.ProviderType);
                    smCmd.Parameters.AddWithValue("@scope", (int)settings.SmartMeter.PlugScope);
                    smCmd.Parameters.AddWithValue("@json", JsonSerializer.Serialize(settings.SmartMeter, JsonOptions));
                    smCmd.Parameters.AddWithValue("@utc", nowIso);
                    await smCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var alertCmd = conn.CreateCommand())
                {
                    alertCmd.Transaction = tx;
                    alertCmd.CommandText = """
                        INSERT INTO budgets_alerts (id, policy_json, updated_utc)
                        VALUES ('default', @json, @utc)
                        ON CONFLICT(id) DO UPDATE SET
                            policy_json = excluded.policy_json,
                            updated_utc = excluded.updated_utc;
                        """;
                    alertCmd.Parameters.AddWithValue("@json", JsonSerializer.Serialize(settings.Alerts, JsonOptions));
                    alertCmd.Parameters.AddWithValue("@utc", nowIso);
                    await alertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task RunRetentionAndRollupAsync(
        DateTimeOffset nowUtc,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var rawCutoffMs = nowUtc.AddDays(-Math.Max(1, settings.RawRetentionDays)).ToUnixTimeMilliseconds();
        var appCutoffMs = nowUtc.AddDays(-Math.Max(1, settings.AppRetentionDays)).ToUnixTimeMilliseconds();
        var minuteCutoffMs = nowUtc.AddDays(-Math.Max(1, settings.MinuteRetentionDays)).ToUnixTimeMilliseconds();
        var hourCutoffMs = nowUtc.AddDays(-Math.Max(1, settings.HourRetentionDays)).ToUnixTimeMilliseconds();

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await RollupRawAndComponentsAsync(conn, tx, rawCutoffMs, cancellationToken).ConfigureAwait(false);
                await RollupAppSamplesAsync(conn, tx, appCutoffMs, cancellationToken).ConfigureAwait(false);
                await RollupBucketTableAsync(conn, tx, "rollups_minute", "rollups_hour", minuteCutoffMs, HourMs, cancellationToken).ConfigureAwait(false);
                await RollupBucketTableAsync(conn, tx, "rollups_hour", "rollups_day", hourCutoffMs, DayMs, cancellationToken).ConfigureAwait(false);

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task BackupDatabaseAsync(string destPath, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(destPath))
        {
            throw new ArgumentException("Backup destination path cannot be empty.", nameof(destPath));
        }

        var fullDest = Path.GetFullPath(destPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullDest)!);
        var tempDest = $"{fullDest}.{Guid.NewGuid():N}.tmp";

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var srcConn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false))
            await using (var dstConn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = tempDest,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString()))
            {
                await dstConn.OpenAsync(cancellationToken).ConfigureAwait(false);
                srcConn.BackupDatabase(dstConn);

                var check = await RunIntegrityCheckOnConnectionAsync(dstConn, cancellationToken).ConfigureAwait(false);
                if (!check.Passed)
                {
                    throw new IOException($"Backed-up database failed integrity check: {check.Detail}");
                }
            }

            File.Move(tempDest, fullDest, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempDest))
            {
                try { File.Delete(tempDest); } catch { }
            }
            _writeGate.Release();
        }
    }

    public async Task<DatabaseIntegrityReport> RestoreDatabaseAsync(string srcPath, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var checkedUtc = DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(srcPath) || !File.Exists(srcPath))
        {
            return new DatabaseIntegrityReport(false, $"Backup file not found: '{srcPath}'.", checkedUtc);
        }

        var fullSrc = Path.GetFullPath(srcPath);
        var preCheck = await ValidateRestoreCandidateAsync(fullSrc, cancellationToken).ConfigureAwait(false);
        if (!preCheck.Passed)
        {
            return preCheck;
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? safetyBackupPath = null;
        try
        {
            Directory.CreateDirectory(_backupDirectory);
            if (File.Exists(_databasePath) && new FileInfo(_databasePath).Length > 0)
            {
                safetyBackupPath = Path.Combine(_backupDirectory, $"pre-restore-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.db");
                await BackupFileUnsafeAsync(_databasePath, safetyBackupPath, cancellationToken).ConfigureAwait(false);
            }

            SqliteConnection.ClearAllPools();
            await BackupFileUnsafeAsync(fullSrc, _databasePath, cancellationToken).ConfigureAwait(false);

            await using var restoredConn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await SchemaMigrations.ApplyMigrationsAsync(restoredConn, cancellationToken).ConfigureAwait(false);
            var postCheck = await RunIntegrityCheckOnConnectionAsync(restoredConn, cancellationToken).ConfigureAwait(false);
            if (!postCheck.Passed)
            {
                if (safetyBackupPath is not null && File.Exists(safetyBackupPath))
                {
                    SqliteConnection.ClearAllPools();
                    await BackupFileUnsafeAsync(safetyBackupPath, _databasePath, cancellationToken).ConfigureAwait(false);
                }

                return new DatabaseIntegrityReport(
                    false,
                    $"Post-restore integrity check failed ({postCheck.Detail}); reverted to pre-restore backup.",
                    DateTimeOffset.UtcNow,
                    safetyBackupPath);
            }

            return new DatabaseIntegrityReport(
                true,
                $"Restored successfully from '{fullSrc}' and passed PRAGMA integrity_check.",
                DateTimeOffset.UtcNow,
                fullSrc);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<(double TotalEnergyKwh, decimal TotalCostVnd, double AvgWatts, double PeakWatts)> GetSummaryAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var fromMs = fromUtc.ToUnixTimeMilliseconds();
        var toMs = toUtc.ToUnixTimeMilliseconds();
        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);

        double totalWh = 0;
        double weightedWatts = 0;
        long totalCount = 0;
        double peakWatts = 0;
        decimal totalCost = 0m;

        // Combine non-overlapping tiers: raw samples + rolled-up minutes/hours/days inside range.
        // Because retention deletes old rows after rolling up, each timestamp exists in at most one tier
        // except partial boundary buckets that were not yet deleted; track rolled bucket ranges cleanly.
        await using (var rawCmd = conn.CreateCommand())
        {
            rawCmd.CommandText = """
                SELECT COALESCE(SUM(delta_kwh * 1000.0), 0.0), COALESCE(SUM(p_total_watts), 0.0),
                       COUNT(*), COALESCE(MAX(p_total_watts), 0.0), cost_vnd
                FROM samples_raw
                WHERE timestamp_unix_ms >= @from_ms AND timestamp_unix_ms <= @to_ms
                GROUP BY cost_vnd;
                """;
            rawCmd.Parameters.AddWithValue("@from_ms", fromMs);
            rawCmd.Parameters.AddWithValue("@to_ms", toMs);
            // Actually fetch per-row only if cost_vnd varies; simpler single scan:
        }

        await using (var rawScan = conn.CreateCommand())
        {
            rawScan.CommandText = """
                SELECT delta_kwh * 1000.0, p_total_watts, cost_vnd
                FROM samples_raw
                WHERE timestamp_unix_ms >= @from_ms AND timestamp_unix_ms <= @to_ms;
                """;
            rawScan.Parameters.AddWithValue("@from_ms", fromMs);
            rawScan.Parameters.AddWithValue("@to_ms", toMs);
            await using var r = await rawScan.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                totalWh += r.GetDouble(0);
                var w = r.GetDouble(1);
                weightedWatts += w;
                totalCount++;
                if (w > peakWatts) peakWatts = w;
                totalCost += ParseDecimal(r.GetString(2));
            }
        }

        foreach (var table in new[] { "rollups_minute", "rollups_hour", "rollups_day" })
        {
            await using var rCmd = conn.CreateCommand();
            rCmd.CommandText = $"""
                SELECT energy_wh, avg_watts, max_watts, cost_vnd, sample_count
                FROM {table}
                WHERE bucket_start_unix_ms >= @from_ms AND bucket_start_unix_ms <= @to_ms;
                """;
            rCmd.Parameters.AddWithValue("@from_ms", fromMs);
            rCmd.Parameters.AddWithValue("@to_ms", toMs);
            await using var r = await rCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                totalWh += r.GetDouble(0);
                var avgW = r.GetDouble(1);
                var maxW = r.GetDouble(2);
                var cnt = Math.Max(1, r.GetInt64(4));
                weightedWatts += avgW * cnt;
                totalCount += cnt;
                if (maxW > peakWatts) peakWatts = maxW;
                totalCost += ParseDecimal(r.GetString(3));
            }
        }

        var avg = totalCount > 0 ? weightedWatts / totalCount : 0.0;
        return (totalWh / 1000.0, totalCost, avg, peakWatts);
    }

    public async Task<IReadOnlyList<DailyEnergySlice>> GetDailyEnergySlicesAsync(
        DateOnly startDateInclusive,
        DateOnly endDateInclusive,
        TimeZoneInfo? timeZone = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var tz = timeZone ?? EvnReferenceSeeds.GetVietnamTimeZone();
        var startLocal = startDateInclusive.ToDateTime(TimeOnly.MinValue);
        var endLocal = endDateInclusive.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var startUtc = new DateTimeOffset(startLocal, tz.GetUtcOffset(startLocal)).ToUniversalTime();
        var endUtc = new DateTimeOffset(endLocal, tz.GetUtcOffset(endLocal)).ToUniversalTime();

        var fromMs = startUtc.ToUnixTimeMilliseconds();
        var toMs = endUtc.ToUnixTimeMilliseconds() - 1;

        var dailyKwh = new SortedDictionary<DateOnly, double>();
        for (var d = startDateInclusive; d <= endDateInclusive; d = d.AddDays(1))
        {
            dailyKwh[d] = 0.0;
        }

        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);

        async Task AccumulateAsync(string sql)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@from_ms", fromMs);
            cmd.Parameters.AddWithValue("@to_ms", toMs);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var tsMs = reader.GetInt64(0);
                var kwh = reader.GetDouble(1);
                var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(tsMs), tz).DateTime);
                if (dailyKwh.ContainsKey(localDate))
                {
                    dailyKwh[localDate] += kwh;
                }
            }
        }

        await AccumulateAsync("SELECT timestamp_unix_ms, delta_kwh FROM samples_raw WHERE timestamp_unix_ms >= @from_ms AND timestamp_unix_ms <= @to_ms;").ConfigureAwait(false);
        await AccumulateAsync("SELECT bucket_start_unix_ms, energy_wh / 1000.0 FROM rollups_minute WHERE bucket_start_unix_ms >= @from_ms AND bucket_start_unix_ms <= @to_ms;").ConfigureAwait(false);
        await AccumulateAsync("SELECT bucket_start_unix_ms, energy_wh / 1000.0 FROM rollups_hour WHERE bucket_start_unix_ms >= @from_ms AND bucket_start_unix_ms <= @to_ms;").ConfigureAwait(false);
        await AccumulateAsync("SELECT bucket_start_unix_ms, energy_wh / 1000.0 FROM rollups_day WHERE bucket_start_unix_ms >= @from_ms AND bucket_start_unix_ms <= @to_ms;").ConfigureAwait(false);

        return dailyKwh.Select(kvp => new DailyEnergySlice(kvp.Key, (decimal)kvp.Value)).ToList();
    }

    public async Task SaveCalibrationProfileAsync(CalibrationProfile profile, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using (var clearCmd = conn.CreateCommand())
                {
                    clearCmd.Transaction = tx;
                    clearCmd.CommandText = "UPDATE calibration_profiles SET is_active = 0 WHERE is_active = 1;";
                    await clearCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var insCmd = conn.CreateCommand())
                {
                    insCmd.Transaction = tx;
                    insCmd.CommandText = """
                        INSERT INTO calibration_profiles (version, updated_utc, profile_json, is_active)
                        VALUES (@ver, @utc, @json, 1)
                        ON CONFLICT(version) DO UPDATE SET
                            updated_utc = excluded.updated_utc,
                            profile_json = excluded.profile_json,
                            is_active = 1;
                        """;
                    insCmd.Parameters.AddWithValue("@ver", profile.Version);
                    insCmd.Parameters.AddWithValue("@utc", profile.UpdatedUtc.ToString("O"));
                    insCmd.Parameters.AddWithValue("@json", JsonSerializer.Serialize(profile, JsonOptions));
                    await insCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<CalibrationProfile?> GetActiveCalibrationProfileAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT profile_json FROM calibration_profiles WHERE is_active = 1 ORDER BY updated_utc DESC LIMIT 1;";
        var raw = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return raw is string json && !string.IsNullOrWhiteSpace(json)
            ? JsonSerializer.Deserialize<CalibrationProfile>(json, JsonOptions)
            : null;
    }

    public async Task<IReadOnlyList<TariffSchedule>> ListTariffsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await using var conn = await OpenConfiguredConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT version_id, source_kind, verified_from_official_web, effective_from_utc,
                   vat_rate, tiers_json, average_reference_rate_vnd, source_url,
                   content_sha256, fetched_utc, decision_title
            FROM tariffs
            ORDER BY effective_from_unix_ms DESC;
            """;

        var list = new List<TariffSchedule>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadTariffSchedule(reader));
        }

        return list;
    }

    private async Task RollupRawAndComponentsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long rawCutoffMs,
        CancellationToken cancellationToken)
    {
        var rawRows = new List<(long Id, long TsMs, double Watts, double EnergyWh, decimal CostVnd, string TariffId)>();
        await using (var selectRaw = conn.CreateCommand())
        {
            selectRaw.Transaction = tx;
            selectRaw.CommandText = """
                SELECT id, timestamp_unix_ms, p_total_watts, delta_kwh * 1000.0, cost_vnd, tariff_version_id
                FROM samples_raw
                WHERE timestamp_unix_ms < @cutoff;
                """;
            selectRaw.Parameters.AddWithValue("@cutoff", rawCutoffMs);
            await using var reader = await selectRaw.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rawRows.Add((
                    reader.GetInt64(0),
                    reader.GetInt64(1),
                    reader.GetDouble(2),
                    reader.GetDouble(3),
                    ParseDecimal(reader.GetString(4)),
                    reader.GetString(5)));
            }
        }

        if (rawRows.Count == 0)
        {
            return;
        }

        var expectedRawEnergyWh = rawRows.Sum(r => r.EnergyWh);
        var expectedRawCostVnd = rawRows.Sum(r => r.CostVnd);

        var minuteGroups = new Dictionary<long, BucketAccumulator>();
        foreach (var r in rawRows)
        {
            var bucketMs = FloorBucket(r.TsMs, MinuteMs);
            if (!minuteGroups.TryGetValue(bucketMs, out var acc))
            {
                acc = new BucketAccumulator(bucketMs, r.Watts, r.Watts, r.Watts, r.EnergyWh, r.CostVnd, r.TariffId, 1);
                minuteGroups[bucketMs] = acc;
            }
            else
            {
                acc.Add(r.Watts, r.Watts, r.Watts, r.EnergyWh, r.CostVnd, r.TariffId, 1);
            }
        }

        double rolledRawEnergyWh = 0;
        decimal rolledRawCostVnd = 0m;
        foreach (var g in minuteGroups.Values)
        {
            await UpsertBucketRowAsync(conn, tx, "rollups_minute", g, cancellationToken).ConfigureAwait(false);
            rolledRawEnergyWh += g.EnergyWh;
            rolledRawCostVnd += g.CostVnd;
        }

        VerifyEnergyConserved("samples_raw -> rollups_minute", expectedRawEnergyWh, rolledRawEnergyWh);
        if (rolledRawCostVnd != expectedRawCostVnd)
        {
            throw new InvalidOperationException($"Cost conservation check failed during samples_raw -> rollups_minute: expected {expectedRawCostVnd}, rolled {rolledRawCostVnd}.");
        }

        var compRows = new List<(long TsMs, string DevId, string CompId, string Name, int Category, double Watts, double EnergyWh)>();
        await using (var selectComp = conn.CreateCommand())
        {
            selectComp.Transaction = tx;
            selectComp.CommandText = """
                SELECT c.timestamp_unix_ms, c.device_id, c.component_id, c.sensor_name, c.category, COALESCE(c.power_watts, 0.0), c.energy_wh
                FROM component_samples_raw c
                INNER JOIN samples_raw s ON s.id = c.sample_id
                WHERE s.timestamp_unix_ms < @cutoff;
                """;
            selectComp.Parameters.AddWithValue("@cutoff", rawCutoffMs);
            await using var reader = await selectComp.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                compRows.Add((
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt32(4),
                    reader.GetDouble(5),
                    reader.GetDouble(6)));
            }
        }

        var expectedCompEnergyWh = compRows.Sum(c => c.EnergyWh);
        var compGroups = new Dictionary<(long DayMs, string DevId, string CompId), ComponentBucketAccumulator>();
        foreach (var c in compRows)
        {
            var dayMs = FloorBucket(c.TsMs, DayMs);
            var key = (dayMs, c.DevId, c.CompId);
            if (!compGroups.TryGetValue(key, out var acc))
            {
                compGroups[key] = new ComponentBucketAccumulator(dayMs, c.DevId, c.CompId, c.Name, c.Category, c.Watts, c.Watts, c.Watts, c.EnergyWh, 1);
            }
            else
            {
                acc.Add(c.Watts, c.EnergyWh);
            }
        }

        double rolledCompEnergyWh = 0;
        foreach (var g in compGroups.Values)
        {
            await UpsertComponentRollupDayAsync(conn, tx, g, cancellationToken).ConfigureAwait(false);
            rolledCompEnergyWh += g.EnergyWh;
        }

        VerifyEnergyConserved("component_samples_raw -> component_rollups_day", expectedCompEnergyWh, rolledCompEnergyWh);

        // Delete child rows BEFORE parent rows to satisfy FK constraint safely
        await using (var delChild = conn.CreateCommand())
        {
            delChild.Transaction = tx;
            delChild.CommandText = """
                DELETE FROM component_samples_raw
                WHERE sample_id IN (SELECT id FROM samples_raw WHERE timestamp_unix_ms < @cutoff);
                """;
            delChild.Parameters.AddWithValue("@cutoff", rawCutoffMs);
            await delChild.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var delParent = conn.CreateCommand())
        {
            delParent.Transaction = tx;
            delParent.CommandText = "DELETE FROM samples_raw WHERE timestamp_unix_ms < @cutoff;";
            delParent.Parameters.AddWithValue("@cutoff", rawCutoffMs);
            await delParent.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RollupAppSamplesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long appCutoffMs,
        CancellationToken cancellationToken)
    {
        var rows = new List<(long TsMs, string Proc, double Watts, double EnergyWh)>();
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = """
                SELECT timestamp_unix_ms, process_name, attributed_watts, energy_wh
                FROM app_energy_samples
                WHERE timestamp_unix_ms < @cutoff;
                """;
            selectCmd.Parameters.AddWithValue("@cutoff", appCutoffMs);
            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetDouble(2), reader.GetDouble(3)));
            }
        }

        if (rows.Count == 0)
        {
            return;
        }

        var expectedEnergyWh = rows.Sum(r => r.EnergyWh);
        var groups = new Dictionary<(long DayMs, string Proc), AppBucketAccumulator>();
        foreach (var r in rows)
        {
            var dayMs = FloorBucket(r.TsMs, DayMs);
            var key = (dayMs, r.Proc);
            if (!groups.TryGetValue(key, out var acc))
            {
                groups[key] = new AppBucketAccumulator(dayMs, r.Proc, r.Watts, r.Watts, r.EnergyWh, 1);
            }
            else
            {
                acc.Add(r.Watts, r.EnergyWh);
            }
        }

        double rolledEnergyWh = 0;
        foreach (var g in groups.Values)
        {
            await UpsertAppRollupDayAsync(conn, tx, g, cancellationToken).ConfigureAwait(false);
            rolledEnergyWh += g.EnergyWh;
        }

        VerifyEnergyConserved("app_energy_samples -> app_rollups_day", expectedEnergyWh, rolledEnergyWh);

        await using var delCmd = conn.CreateCommand();
        delCmd.Transaction = tx;
        delCmd.CommandText = "DELETE FROM app_energy_samples WHERE timestamp_unix_ms < @cutoff;";
        delCmd.Parameters.AddWithValue("@cutoff", appCutoffMs);
        await delCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RollupBucketTableAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sourceTable,
        string targetTable,
        long cutoffMs,
        long targetBucketSizeMs,
        CancellationToken cancellationToken)
    {
        var rows = new List<(long BucketMs, double Avg, double Min, double Max, double EnergyWh, decimal CostVnd, string TariffId, long Count)>();
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = $"""
                SELECT bucket_start_unix_ms, avg_watts, min_watts, max_watts, energy_wh, cost_vnd, tariff_version_id, sample_count
                FROM {sourceTable}
                WHERE bucket_start_unix_ms < @cutoff;
                """;
            selectCmd.Parameters.AddWithValue("@cutoff", cutoffMs);
            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((
                    reader.GetInt64(0),
                    reader.GetDouble(1),
                    reader.GetDouble(2),
                    reader.GetDouble(3),
                    reader.GetDouble(4),
                    ParseDecimal(reader.GetString(5)),
                    reader.GetString(6),
                    reader.GetInt64(7)));
            }
        }

        if (rows.Count == 0)
        {
            return;
        }

        var expectedEnergyWh = rows.Sum(r => r.EnergyWh);
        var expectedCostVnd = rows.Sum(r => r.CostVnd);

        var groups = new Dictionary<long, BucketAccumulator>();
        foreach (var r in rows)
        {
            var bucketMs = FloorBucket(r.BucketMs, targetBucketSizeMs);
            if (!groups.TryGetValue(bucketMs, out var acc))
            {
                groups[bucketMs] = new BucketAccumulator(bucketMs, r.Avg, r.Min, r.Max, r.EnergyWh, r.CostVnd, r.TariffId, r.Count);
            }
            else
            {
                acc.Add(r.Avg, r.Min, r.Max, r.EnergyWh, r.CostVnd, r.TariffId, r.Count);
            }
        }

        double rolledEnergyWh = 0;
        decimal rolledCostVnd = 0m;
        foreach (var g in groups.Values)
        {
            await UpsertBucketRowAsync(conn, tx, targetTable, g, cancellationToken).ConfigureAwait(false);
            rolledEnergyWh += g.EnergyWh;
            rolledCostVnd += g.CostVnd;
        }

        VerifyEnergyConserved($"{sourceTable} -> {targetTable}", expectedEnergyWh, rolledEnergyWh);
        if (rolledCostVnd != expectedCostVnd)
        {
            throw new InvalidOperationException($"Cost conservation check failed during {sourceTable} -> {targetTable}: expected {expectedCostVnd}, rolled {rolledCostVnd}.");
        }

        await using var delCmd = conn.CreateCommand();
        delCmd.Transaction = tx;
        delCmd.CommandText = $"DELETE FROM {sourceTable} WHERE bucket_start_unix_ms < @cutoff;";
        delCmd.Parameters.AddWithValue("@cutoff", cutoffMs);
        await delCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertBucketRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string tableName,
        BucketAccumulator acc,
        CancellationToken cancellationToken)
    {
        double existingAvg = 0, existingMin = 0, existingMax = 0, existingEnergy = 0;
        decimal existingCost = 0m;
        long existingCount = 0;
        var hasExisting = false;

        await using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = $"""
                SELECT avg_watts, min_watts, max_watts, energy_wh, cost_vnd, sample_count
                FROM {tableName}
                WHERE bucket_start_unix_ms = @bms;
                """;
            sel.Parameters.AddWithValue("@bms", acc.BucketMs);
            await using var r = await sel.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                hasExisting = true;
                existingAvg = r.GetDouble(0);
                existingMin = r.GetDouble(1);
                existingMax = r.GetDouble(2);
                existingEnergy = r.GetDouble(3);
                existingCost = ParseDecimal(r.GetString(4));
                existingCount = r.GetInt64(5);
            }
        }

        var totalCount = existingCount + acc.SampleCount;
        var mergedAvg = totalCount > 0
            ? ((existingAvg * existingCount) + (acc.AvgWatts * acc.SampleCount)) / totalCount
            : acc.AvgWatts;
        var mergedMin = hasExisting ? Math.Min(existingMin, acc.MinWatts) : acc.MinWatts;
        var mergedMax = hasExisting ? Math.Max(existingMax, acc.MaxWatts) : acc.MaxWatts;
        var mergedEnergy = existingEnergy + acc.EnergyWh;
        var mergedCost = existingCost + acc.CostVnd;

        await using var upsert = conn.CreateCommand();
        upsert.Transaction = tx;
        upsert.CommandText = $"""
            INSERT INTO {tableName} (
                bucket_start_unix_ms, bucket_start_utc, avg_watts, min_watts, max_watts,
                energy_wh, cost_vnd, tariff_version_id, sample_count
            ) VALUES (
                @bms, @butc, @avg, @min, @max,
                @energy, @cost, @tariff, @cnt
            )
            ON CONFLICT(bucket_start_unix_ms) DO UPDATE SET
                avg_watts = excluded.avg_watts,
                min_watts = excluded.min_watts,
                max_watts = excluded.max_watts,
                energy_wh = excluded.energy_wh,
                cost_vnd = excluded.cost_vnd,
                tariff_version_id = excluded.tariff_version_id,
                sample_count = excluded.sample_count;
            """;
        upsert.Parameters.AddWithValue("@bms", acc.BucketMs);
        upsert.Parameters.AddWithValue("@butc", DateTimeOffset.FromUnixTimeMilliseconds(acc.BucketMs).ToString("O"));
        upsert.Parameters.AddWithValue("@avg", mergedAvg);
        upsert.Parameters.AddWithValue("@min", mergedMin);
        upsert.Parameters.AddWithValue("@max", mergedMax);
        upsert.Parameters.AddWithValue("@energy", mergedEnergy);
        upsert.Parameters.AddWithValue("@cost", mergedCost.ToString(CultureInfo.InvariantCulture));
        upsert.Parameters.AddWithValue("@tariff", acc.TariffVersionId);
        upsert.Parameters.AddWithValue("@cnt", totalCount);
        await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertComponentRollupDayAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        ComponentBucketAccumulator acc,
        CancellationToken cancellationToken)
    {
        double existingAvg = 0, existingMin = 0, existingMax = 0, existingEnergy = 0;
        long existingCount = 0;
        var hasExisting = false;

        await using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = """
                SELECT avg_watts, min_watts, max_watts, energy_wh, sample_count
                FROM component_rollups_day
                WHERE bucket_day_unix_ms = @day AND device_id = @dev AND component_id = @comp;
                """;
            sel.Parameters.AddWithValue("@day", acc.DayMs);
            sel.Parameters.AddWithValue("@dev", acc.DeviceId);
            sel.Parameters.AddWithValue("@comp", acc.ComponentId);
            await using var r = await sel.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                hasExisting = true;
                existingAvg = r.GetDouble(0);
                existingMin = r.GetDouble(1);
                existingMax = r.GetDouble(2);
                existingEnergy = r.GetDouble(3);
                existingCount = r.GetInt64(4);
            }
        }

        var totalCount = existingCount + acc.SampleCount;
        var mergedAvg = totalCount > 0
            ? ((existingAvg * existingCount) + (acc.AvgWatts * acc.SampleCount)) / totalCount
            : acc.AvgWatts;

        await using var upsert = conn.CreateCommand();
        upsert.Transaction = tx;
        upsert.CommandText = """
            INSERT INTO component_rollups_day (
                bucket_day_unix_ms, bucket_day_utc, device_id, component_id, component_name,
                category, avg_watts, min_watts, max_watts, energy_wh, sample_count
            ) VALUES (
                @day, @day_utc, @dev, @comp, @name,
                @cat, @avg, @min, @max, @energy, @cnt
            )
            ON CONFLICT(bucket_day_unix_ms, device_id, component_id) DO UPDATE SET
                avg_watts = excluded.avg_watts,
                min_watts = excluded.min_watts,
                max_watts = excluded.max_watts,
                energy_wh = excluded.energy_wh,
                sample_count = excluded.sample_count;
            """;
        upsert.Parameters.AddWithValue("@day", acc.DayMs);
        upsert.Parameters.AddWithValue("@day_utc", DateTimeOffset.FromUnixTimeMilliseconds(acc.DayMs).ToString("O"));
        upsert.Parameters.AddWithValue("@dev", acc.DeviceId);
        upsert.Parameters.AddWithValue("@comp", acc.ComponentId);
        upsert.Parameters.AddWithValue("@name", acc.ComponentName);
        upsert.Parameters.AddWithValue("@cat", acc.Category);
        upsert.Parameters.AddWithValue("@avg", mergedAvg);
        upsert.Parameters.AddWithValue("@min", hasExisting ? Math.Min(existingMin, acc.MinWatts) : acc.MinWatts);
        upsert.Parameters.AddWithValue("@max", hasExisting ? Math.Max(existingMax, acc.MaxWatts) : acc.MaxWatts);
        upsert.Parameters.AddWithValue("@energy", existingEnergy + acc.EnergyWh);
        upsert.Parameters.AddWithValue("@cnt", totalCount);
        await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertAppRollupDayAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        AppBucketAccumulator acc,
        CancellationToken cancellationToken)
    {
        double existingAvg = 0, existingPeak = 0, existingEnergy = 0;
        long existingCount = 0;
        var hasExisting = false;

        await using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = """
                SELECT avg_watts, peak_watts, energy_wh, sample_count
                FROM app_rollups_day
                WHERE bucket_day_unix_ms = @day AND process_name = @proc;
                """;
            sel.Parameters.AddWithValue("@day", acc.DayMs);
            sel.Parameters.AddWithValue("@proc", acc.ProcessName);
            await using var r = await sel.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                hasExisting = true;
                existingAvg = r.GetDouble(0);
                existingPeak = r.GetDouble(1);
                existingEnergy = r.GetDouble(2);
                existingCount = r.GetInt64(3);
            }
        }

        var totalCount = existingCount + acc.SampleCount;
        var mergedAvg = totalCount > 0
            ? ((existingAvg * existingCount) + (acc.AvgWatts * acc.SampleCount)) / totalCount
            : acc.AvgWatts;

        await using var upsert = conn.CreateCommand();
        upsert.Transaction = tx;
        upsert.CommandText = """
            INSERT INTO app_rollups_day (
                bucket_day_unix_ms, bucket_day_utc, process_name, avg_watts, peak_watts, energy_wh, sample_count
            ) VALUES (
                @day, @day_utc, @proc, @avg, @peak, @energy, @cnt
            )
            ON CONFLICT(bucket_day_unix_ms, process_name) DO UPDATE SET
                avg_watts = excluded.avg_watts,
                peak_watts = excluded.peak_watts,
                energy_wh = excluded.energy_wh,
                sample_count = excluded.sample_count;
            """;
        upsert.Parameters.AddWithValue("@day", acc.DayMs);
        upsert.Parameters.AddWithValue("@day_utc", DateTimeOffset.FromUnixTimeMilliseconds(acc.DayMs).ToString("O"));
        upsert.Parameters.AddWithValue("@proc", acc.ProcessName);
        upsert.Parameters.AddWithValue("@avg", mergedAvg);
        upsert.Parameters.AddWithValue("@peak", hasExisting ? Math.Max(existingPeak, acc.PeakWatts) : acc.PeakWatts);
        upsert.Parameters.AddWithValue("@energy", existingEnergy + acc.EnergyWh);
        upsert.Parameters.AddWithValue("@cnt", totalCount);
        await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenConfiguredConnectionAsync(CancellationToken cancellationToken)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ApplyPragmasAsync(conn, cancellationToken).ConfigureAwait(false);
        return conn;
    }

    private static async Task ApplyPragmasAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA temp_store=MEMORY;
            PRAGMA busy_timeout=5000;
            PRAGMA foreign_keys=ON;
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<DatabaseIntegrityReport> RunIntegrityCheckInternalAsync(
        string dbPath,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            return await RunIntegrityCheckOnConnectionAsync(conn, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new DatabaseIntegrityReport(false, $"Failed to open database for integrity check: {ex.Message}", DateTimeOffset.UtcNow);
        }
    }

    private static async Task<DatabaseIntegrityReport> RunIntegrityCheckOnConnectionAsync(
        SqliteConnection conn,
        CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check;";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            lines.Add(reader.GetString(0));
        }

        var passed = lines.Count == 1 && string.Equals(lines[0], "ok", StringComparison.OrdinalIgnoreCase);
        var detail = passed ? "ok" : string.Join("; ", lines);
        return new DatabaseIntegrityReport(passed, detail, DateTimeOffset.UtcNow);
    }

    private async Task<DatabaseIntegrityReport> ValidateRestoreCandidateAsync(string srcPath, CancellationToken cancellationToken)
    {
        try
        {
            await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = srcPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            var integrity = await RunIntegrityCheckOnConnectionAsync(conn, cancellationToken).ConfigureAwait(false);
            if (!integrity.Passed)
            {
                return integrity;
            }

            await using var tableCmd = conn.CreateCommand();
            tableCmd.CommandText = """
                SELECT COUNT(*) FROM sqlite_master
                WHERE type = 'table' AND name IN ('schema_migrations', 'samples_raw', 'tariffs');
                """;
            var count = Convert.ToInt64(await tableCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            if (count < 3)
            {
                return new DatabaseIntegrityReport(false, "Backup file does not contain a valid WattScope schema.", DateTimeOffset.UtcNow);
            }

            return new DatabaseIntegrityReport(true, "Pre-restore validation passed.", DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            return new DatabaseIntegrityReport(false, $"Invalid backup file: {ex.Message}", DateTimeOffset.UtcNow);
        }
    }

    private async Task<string?> TryAutoFallbackFromLatestBackupAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_backupDirectory))
        {
            return null;
        }

        var candidates = Directory.GetFiles(_backupDirectory, "*.db")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();

        foreach (var candidate in candidates)
        {
            var check = await ValidateRestoreCandidateAsync(candidate, cancellationToken).ConfigureAwait(false);
            if (!check.Passed)
            {
                continue;
            }

            var corruptCopy = $"{_databasePath}.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
            SqliteConnection.ClearAllPools();
            if (File.Exists(_databasePath))
            {
                File.Move(_databasePath, corruptCopy, overwrite: true);
            }

            await BackupFileUnsafeAsync(candidate, _databasePath, cancellationToken).ConfigureAwait(false);
            return candidate;
        }

        return null;
    }

    private static async Task BackupFileUnsafeAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await using var src = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await using var dst = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = destinationPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());

        await src.OpenAsync(cancellationToken).ConfigureAwait(false);
        await dst.OpenAsync(cancellationToken).ConfigureAwait(false);
        src.BackupDatabase(dst);
    }

    private static async Task<IReadOnlyList<EnergyGapRecord>> QueryGapsAsync(
        SqliteConnection conn,
        long fromMs,
        long toMs,
        CancellationToken cancellationToken)
    {
        var gaps = new List<EnergyGapRecord>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, start_utc, end_utc, reason, unmeasured_estimate_flag, note
            FROM energy_gaps
            WHERE end_unix_ms >= @from_ms AND start_unix_ms <= @to_ms
            ORDER BY start_unix_ms ASC;
            """;
        cmd.Parameters.AddWithValue("@from_ms", fromMs);
        cmd.Parameters.AddWithValue("@to_ms", toMs);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            gaps.Add(new EnergyGapRecord(
                reader.GetString(0),
                DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                (EnergyGapReason)reader.GetInt32(3),
                reader.GetInt32(4) != 0,
                reader.GetString(5)));
        }

        return gaps;
    }

    private static IReadOnlyList<RollupBucket> DownsampleBucketsForDisplay(List<RollupBucket> source, int maxPoints)
    {
        if (maxPoints <= 0 || source.Count <= maxPoints)
        {
            return source;
        }

        var groupSize = (int)Math.Ceiling(source.Count / (double)maxPoints);
        var result = new List<RollupBucket>(maxPoints);

        for (var i = 0; i < source.Count; i += groupSize)
        {
            var count = Math.Min(groupSize, source.Count - i);
            var first = source[i];
            double weightedSum = 0;
            long totalSamples = 0;
            var minW = double.MaxValue;
            var maxW = double.MinValue;
            double energyWh = 0;
            decimal cost = 0m;

            for (var j = 0; j < count; j++)
            {
                var item = source[i + j];
                var sc = Math.Max(1, item.SampleCount);
                weightedSum += item.AvgWatts * sc;
                totalSamples += sc;
                if (item.MinWatts < minW) minW = item.MinWatts;
                if (item.MaxWatts > maxW) maxW = item.MaxWatts;
                energyWh += item.EnergyWh;
                cost += item.CostVnd;
            }

            result.Add(new RollupBucket(
                first.BucketStartUtc,
                totalSamples > 0 ? weightedSum / totalSamples : first.AvgWatts,
                minW,
                maxW,
                energyWh,
                cost,
                first.TariffVersionId,
                (int)Math.Min(int.MaxValue, totalSamples)));
        }

        return result;
    }

    private static TariffSchedule ReadTariffSchedule(SqliteDataReader reader)
    {
        var tiersJson = reader.GetString(5);
        var tiers = JsonSerializer.Deserialize<List<TariffTier>>(tiersJson, JsonOptions) ?? new List<TariffTier>();
        decimal? avgRef = reader.IsDBNull(6) ? null : ParseDecimal(reader.GetString(6));

        return new TariffSchedule
        {
            VersionId = reader.GetString(0),
            SourceKind = (TariffSourceKind)reader.GetInt32(1),
            VerifiedFromOfficialWeb = reader.GetInt32(2) != 0,
            EffectiveFromUtc = DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            VatRate = ParseDecimal(reader.GetString(4)),
            Tiers = tiers,
            AverageReferenceRateVnd = avgRef,
            SourceUrl = reader.GetString(7),
            ContentSha256 = reader.GetString(8),
            FetchedUtc = DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            DecisionTitle = reader.GetString(10)
        };
    }

    private static async Task UpsertSettingKvAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string key,
        string valueJson,
        string updatedUtc,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO settings_kv (key, value_json, updated_utc)
            VALUES (@k, @v, @utc)
            ON CONFLICT(key) DO UPDATE SET
                value_json = excluded.value_json,
                updated_utc = excluded.updated_utc;
            """;
        cmd.Parameters.AddWithValue("@k", key);
        cmd.Parameters.AddWithValue("@v", valueJson);
        cmd.Parameters.AddWithValue("@utc", updatedUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void VerifyEnergyConserved(string stage, double expectedWh, double actualWh)
    {
        var tolerance = Math.Max(1e-6, Math.Abs(expectedWh) * 1e-6);
        if (Math.Abs(actualWh - expectedWh) > tolerance)
        {
            throw new InvalidOperationException(
                $"Energy conservation check failed during {stage}: expected {expectedWh:F9} Wh, actual {actualWh:F9} Wh.");
        }
    }

    private static long FloorBucket(long timestampMs, long bucketSizeMs)
    {
        var rem = timestampMs % bucketSizeMs;
        if (rem < 0) rem += bucketSizeMs;
        return timestampMs - rem;
    }

    private static double SanitizeReal(double value) => double.IsFinite(value) ? value : 0.0;

    private static object DbRealOrNull(double? value) =>
        value is double d && double.IsFinite(d) ? d : DBNull.Value;

    private static decimal ParseDecimal(string text) =>
        decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var val) ? val : 0m;

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(SqliteTelemetryDatabase));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _writeGate.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class BucketAccumulator
    {
        public long BucketMs { get; }
        public double AvgWatts { get; private set; }
        public double MinWatts { get; private set; }
        public double MaxWatts { get; private set; }
        public double EnergyWh { get; private set; }
        public decimal CostVnd { get; private set; }
        public string TariffVersionId { get; private set; }
        public long SampleCount { get; private set; }

        public BucketAccumulator(long bucketMs, double avg, double min, double max, double energyWh, decimal costVnd, string tariffId, long count)
        {
            BucketMs = bucketMs;
            AvgWatts = avg;
            MinWatts = min;
            MaxWatts = max;
            EnergyWh = energyWh;
            CostVnd = costVnd;
            TariffVersionId = tariffId;
            SampleCount = count;
        }

        public void Add(double avg, double min, double max, double energyWh, decimal costVnd, string tariffId, long count)
        {
            var newTotal = SampleCount + count;
            AvgWatts = newTotal > 0 ? ((AvgWatts * SampleCount) + (avg * count)) / newTotal : avg;
            MinWatts = Math.Min(MinWatts, min);
            MaxWatts = Math.Max(MaxWatts, max);
            EnergyWh += energyWh;
            CostVnd += costVnd;
            TariffVersionId = tariffId;
            SampleCount = newTotal;
        }
    }

    private sealed class ComponentBucketAccumulator
    {
        public long DayMs { get; }
        public string DeviceId { get; }
        public string ComponentId { get; }
        public string ComponentName { get; }
        public int Category { get; }
        public double AvgWatts { get; private set; }
        public double MinWatts { get; private set; }
        public double MaxWatts { get; private set; }
        public double EnergyWh { get; private set; }
        public long SampleCount { get; private set; }

        public ComponentBucketAccumulator(long dayMs, string devId, string compId, string name, int cat, double avg, double min, double max, double energyWh, long count)
        {
            DayMs = dayMs;
            DeviceId = devId;
            ComponentId = compId;
            ComponentName = name;
            Category = cat;
            AvgWatts = avg;
            MinWatts = min;
            MaxWatts = max;
            EnergyWh = energyWh;
            SampleCount = count;
        }

        public void Add(double watts, double energyWh)
        {
            var newTotal = SampleCount + 1;
            AvgWatts = ((AvgWatts * SampleCount) + watts) / newTotal;
            MinWatts = Math.Min(MinWatts, watts);
            MaxWatts = Math.Max(MaxWatts, watts);
            EnergyWh += energyWh;
            SampleCount = newTotal;
        }
    }

    private sealed class AppBucketAccumulator
    {
        public long DayMs { get; }
        public string ProcessName { get; }
        public double AvgWatts { get; private set; }
        public double PeakWatts { get; private set; }
        public double EnergyWh { get; private set; }
        public long SampleCount { get; private set; }

        public AppBucketAccumulator(long dayMs, string proc, double avg, double peak, double energyWh, long count)
        {
            DayMs = dayMs;
            ProcessName = proc;
            AvgWatts = avg;
            PeakWatts = peak;
            EnergyWh = energyWh;
            SampleCount = count;
        }

        public void Add(double watts, double energyWh)
        {
            var newTotal = SampleCount + 1;
            AvgWatts = ((AvgWatts * SampleCount) + watts) / newTotal;
            PeakWatts = Math.Max(PeakWatts, watts);
            EnergyWh += energyWh;
            SampleCount = newTotal;
        }
    }

    private sealed class AppAggregate
    {
        public string ProcessName { get; }
        public int LastPid { get; }
        public double CpuSum { get; }
        public double GpuSum { get; }
        public double DiskSum { get; }
        public double MemSum { get; }
        public double WattsSum { get; set; }
        public double EnergyWh { get; set; }
        public long SampleCount { get; set; }
        public double AverageWatts => SampleCount > 0 ? WattsSum / SampleCount : 0.0;

        public AppAggregate(string proc, int pid, double cpuSum, double gpuSum, double diskSum, double memSum, double wattsSum, double energyWh, long count)
        {
            ProcessName = proc;
            LastPid = pid;
            CpuSum = cpuSum;
            GpuSum = gpuSum;
            DiskSum = diskSum;
            MemSum = memSum;
            WattsSum = wattsSum;
            EnergyWh = energyWh;
            SampleCount = count;
        }
    }
}
