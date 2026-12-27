using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WattScope.Analytics;
using WattScope.BillingEngine;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Models;
using WattScope.Database;
using WattScope.Notifications;
using WattScope.TariffUpdater;
using Xunit;

namespace WattScope.Tests;

internal sealed class FakeProcessMetricsSource : IProcessMetricsSource
{
    private readonly IReadOnlyList<ProcessActivityMetric> _metrics;
    public FakeProcessMetricsSource(IReadOnlyList<ProcessActivityMetric> metrics) => _metrics = metrics;
    public IReadOnlyList<ProcessActivityMetric> SampleProcesses(TimeSpan delta) => _metrics;
}

internal sealed class RecordingAlertSink : IAlertSink
{
    public List<AlertNotification> Received { get; } = new();

    public Task DispatchAsync(AlertNotification alert, AlertPolicy policy, CancellationToken cancellationToken = default)
    {
        Received.Add(alert);
        return Task.CompletedTask;
    }
}

public sealed class DatabaseAndAnalyticsTests : IDisposable
{
    private readonly string _tempDir;

    public DatabaseAndAnalyticsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "WattScopeTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    private static (PowerBreakdown Breakdown, EnergyDeltaResult Delta, decimal CostVnd, string TariffId) MakeDbRow(
        DateTimeOffset tsUtc,
        double watts,
        double deltaKwh,
        decimal costVnd)
    {
        var comp = new TelemetrySample
        {
            DeviceId = "cpu0",
            ComponentId = "cpu0",
            SensorId = "cpu:pkg",
            SensorName = "CPU Package",
            Provider = "SimProvider",
            Category = ComponentCategory.CpuPackage,
            TimestampUtc = tsUtc,
            MonotonicTicks = tsUtc.ToUnixTimeMilliseconds() * 10_000L,
            PowerWatts = watts * 0.85,
            MeasurementScope = MeasurementScope.CpuPackage,
            MeasurementType = MeasurementType.HardwareReported,
            Confidence = ConfidenceInfo.High(),
            SampleAge = TimeSpan.Zero,
            Status = SensorStatus.Ok
        };

        var breakdown = new PowerBreakdown
        {
            TimestampUtc = tsUtc,
            MonotonicTicks = comp.MonotonicTicks,
            PDcWatts = watts * 0.85,
            PPcAcWatts = watts,
            PPsuLossWatts = watts * 0.15,
            PMonitorsWatts = 0.0,
            PExternalWatts = 0.0,
            PTotalWatts = watts,
            PsuEfficiency = 0.85,
            PsuLoadFraction = 0.40,
            OperatingMode = OperatingMode.SoftwareEstimation,
            ComponentSamples = [comp],
            OverallMeasurementType = MeasurementType.HardwareReported,
            OverallConfidence = ConfidenceInfo.High()
        };

        var delta = new EnergyDeltaResult(deltaKwh, 10.0, IntegrationMethod.Trapezoidal);
        return (breakdown, delta, costVnd, EvnReferenceSeeds.Decision2892VersionId);
    }

    [Fact]
    public async Task SqliteWalConcurrency_IntegrityCheck_AndHotBackupRestore()
    {
        var dbPath = Path.Combine(_tempDir, "wattscope.db");
        var backupPath = Path.Combine(_tempDir, "hot_backup.db");

        await using var db = new SqliteTelemetryDatabase(dbPath);
        await db.InitializeAsync();

        var initReport = await db.RunIntegrityCheckAsync();
        Assert.True(initReport.Passed);

        var t0 = new DateTimeOffset(2026, 11, 15, 10, 0, 0, TimeSpan.Zero);

        // Concurrent writers + timeline readers + live hot backup under WAL mode
        var writerTask = Task.Run(async () =>
        {
            for (int w = 0; w < 10; w++)
            {
                var batch = Enumerable.Range(0, 5)
                    .Select(i => MakeDbRow(t0.AddSeconds(w * 5 + i), 200.0, 0.001, 2.5m))
                    .ToList();
                await db.InsertSampleBatchAsync(batch);
            }
        });

        var readerTask = Task.Run(async () =>
        {
            for (int r = 0; r < 10; r++)
            {
                _ = await db.GetTimelineAsync(new TimelineQuery(t0.AddMinutes(-1), t0.AddMinutes(5), TimelineResolution.Raw));
                await Task.Delay(5);
            }
        });

        await Task.WhenAll(writerTask, readerTask);
        await db.BackupDatabaseAsync(backupPath);
        Assert.True(File.Exists(backupPath));

        // Corrupt restore candidate must be rejected safely without damaging live DB
        var corruptFile = Path.Combine(_tempDir, "corrupt.db");
        await File.WriteAllBytesAsync(corruptFile, Encoding.UTF8.GetBytes("NOT A SQLITE FILE"));
        var badRestore = await db.RestoreDatabaseAsync(corruptFile);
        Assert.False(badRestore.Passed);

        // Insert extra row after backup, then restore from hot backup and verify state reverted cleanly
        await db.InsertSampleBatchAsync([MakeDbRow(t0.AddMinutes(10), 500.0, 0.5, 1000m)]);
        var restoreReport = await db.RestoreDatabaseAsync(backupPath);
        Assert.True(restoreReport.Passed);

        var summary = await db.GetSummaryAsync(t0.AddMinutes(-1), t0.AddMinutes(15));
        Assert.Equal(50 * 0.001, summary.TotalEnergyKwh, precision: 6);
        Assert.Equal(50 * 2.5m, summary.TotalCostVnd);
    }

    [Fact]
    public async Task SqliteRetentionAndRollup_FkSafeAndConservesTotalEnergyAndCost()
    {
        var dbPath = Path.Combine(_tempDir, "rollup.db");
        await using var db = new SqliteTelemetryDatabase(dbPath);
        await db.InitializeAsync();

        var now = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        var oldBase = now.AddDays(-10); // older than RawRetentionDays=7

        var oldBatch = Enumerable.Range(0, 12)
            .Select(i => MakeDbRow(oldBase.AddSeconds(i * 10), 180.0 + i * 5.0, 0.0005, 1.25m))
            .ToList();
        var recentBatch = new[] { MakeDbRow(now.AddHours(-1), 220.0, 0.002, 5.0m) };

        await db.InsertSampleBatchAsync(oldBatch);
        await db.InsertSampleBatchAsync(recentBatch);

        var oldAppSamples = new[]
        {
            new AppEnergySample(now.AddDays(-40), "game.exe", 1234, 45.0, 70.0, 1024.0, 2048.0, 180.0, 3.5),
            new AppEnergySample(now.AddDays(-40).AddMinutes(5), "game.exe", 1234, 40.0, 65.0, 512.0, 2048.0, 160.0, 2.5),
            new AppEnergySample(now.AddHours(-2), "browser.exe", 5678, 5.0, 2.0, 100.0, 512.0, 18.0, 1.0)
        };
        await db.InsertAppSamplesAsync(oldAppSamples);

        var settings = new AppSettings
        {
            RawRetentionDays = 7,
            AppRetentionDays = 30,
            MinuteRetentionDays = 90,
            HourRetentionDays = 730
        };

        await db.RunRetentionAndRollupAsync(now, settings);

        // Verify conservation: total energy & cost across raw + rolled-up tiers equals original sum
        var summary = await db.GetSummaryAsync(oldBase.AddHours(-1), now.AddHours(1));
        Assert.Equal(12 * 0.0005 + 0.002, summary.TotalEnergyKwh, precision: 8);
        Assert.Equal(12 * 1.25m + 5.0m, summary.TotalCostVnd);

        // Verify expired child & parent raw rows were deleted cleanly without FK error
        var oldRawCheck = await db.GetTimelineAsync(new TimelineQuery(oldBase.AddMinutes(-1), oldBase.AddMinutes(5), TimelineResolution.Raw));
        Assert.Empty(oldRawCheck.Buckets);

        var rolledMinute = await db.GetTimelineAsync(new TimelineQuery(oldBase.AddMinutes(-1), oldBase.AddMinutes(5), TimelineResolution.Minute));
        Assert.NotEmpty(rolledMinute.Buckets);

        // Verify app_rollups_day conserved 3.5 + 2.5 = 6.0 Wh for game.exe
        var topApps = await db.GetTopAppsAsync(now.AddDays(-45), now);
        var game = Assert.Single(topApps, a => a.ProcessName == "game.exe");
        Assert.Equal(6.0, game.EnergyWh, precision: 6);
    }

    [Fact]
    public async Task TariffValidatorParserAndUpdater_RejectsInvalidOrMaliciousHtmlAndPreservesOfflineCache()
    {
        // 1) Validator rejects invalid tier count / non-contiguous / out-of-bounds prices
        var seed = EvnReferenceSeeds.CreateDecision2892ReferenceSeed();
        Assert.True(TariffScheduleValidator.Validate(seed).IsValid);

        var nonContiguous = seed with
        {
            Tiers =
            [
                new(1, 0m, 100m, 1901m),
                new(2, 105m, 200m, 2289m),
                new(3, 200m, 400m, 2894m),
                new(4, 400m, null, 3456m)
            ]
        };
        Assert.False(TariffScheduleValidator.Validate(nonContiguous).IsValid);

        // 2) HTML parser safely strips <script> and parses valid official table, rejects malicious/garbage HTML
        const string validOfficialHtml = """
            <html><body>
            <script>alert('xss');</script>
            <h1>Quyết định 2892/QĐ-BCT áp dụng từ 01/11/2026 (VAT 8%)</h1>
            <table>
              <tr><td>Bậc 1: Cho kWh từ 0 - 100</td><td>1.901</td></tr>
              <tr><td>Bậc 2: Cho kWh từ 101 - 200</td><td>2.289</td></tr>
              <tr><td>Bậc 3: Cho kWh từ 201 - 400</td><td>2.894</td></tr>
              <tr><td>Bậc 4: Cho kWh từ 401 - 700</td><td>3.456</td></tr>
              <tr><td>Bậc 5: Cho kWh từ 701 trở lên</td><td>3.844</td></tr>
            </table>
            </body></html>
            """;

        var parsed = TariffHtmlParser.TryParseOfficialHtml(validOfficialHtml, "https://www.evn.com.vn/test", DateTimeOffset.UtcNow);
        Assert.NotNull(parsed);
        Assert.True(parsed!.VerifiedFromOfficialWeb);
        Assert.Equal(5, parsed.Tiers.Count);
        Assert.Equal(1901m, parsed.Tiers[0].UnitPriceExVatVnd);
        Assert.Equal(3844m, parsed.Tiers[4].UnitPriceExVatVnd);

        Assert.Null(TariffHtmlParser.TryParseOfficialHtml("<script>eval('bad')</script><div>no tiers here</div>", "https://www.evn.com.vn/", DateTimeOffset.UtcNow));

        // 3) Updater rejects tampered/unverified response & keeps cached schedule intact
        var cachePath = Path.Combine(_tempDir, "tariff_cache.json");
        var http = new HttpClient(new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<script>malicious()</script><html>invalid tariff payload</html>", Encoding.UTF8, "text/html")
        }));

        using var updater = new EvnTariffUpdater(
            new TariffUpdaterOptions
            {
                OfficialUrls = ["https://www.evn.com.vn/test-tariff"],
                MaxRetriesPerSource = 0,
                InitialBackoff = TimeSpan.Zero,
                CacheFilePath = cachePath
            },
            httpClient: http,
            initialActiveSchedule: seed);

        var outcome = await updater.CheckForUpdatesAsync(force: true);
        Assert.Equal(TariffUpdateStatus.UnverifiedRejected, outcome.Status);
        Assert.Equal(seed.VersionId, updater.ActiveSchedule.VersionId);
        Assert.False(updater.ActiveSchedule.VerifiedFromOfficialWeb);
    }

    [Fact]
    public async Task AppEnergyProfiler_EnforcesStrictConservationInvariant()
    {
        var breakdown = new PowerBreakdown
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            PDcWatts = 140.0,
            PPcAcWatts = 180.0,
            PTotalWatts = 200.0,
            OverallConfidence = ConfidenceInfo.High(),
            ComponentSamples =
            [
                new TelemetrySample
                {
                    DeviceId = "cpu0", ComponentId = "cpu0", SensorId = "cpu:pkg", SensorName = "CPU",
                    Provider = "Sim", Category = ComponentCategory.CpuPackage, PowerWatts = 80.0,
                    MeasurementScope = MeasurementScope.CpuPackage, MeasurementType = MeasurementType.HardwareReported,
                    Confidence = ConfidenceInfo.High(), Status = SensorStatus.Ok
                },
                new TelemetrySample
                {
                    DeviceId = "gpu0", ComponentId = "gpu0", SensorId = "gpu:board", SensorName = "GPU",
                    Provider = "Sim", Category = ComponentCategory.GpuBoard, PowerWatts = 50.0,
                    MeasurementScope = MeasurementScope.GpuBoard, MeasurementType = MeasurementType.HardwareReported,
                    Confidence = ConfidenceInfo.High(), Status = SensorStatus.Ok
                },
                new TelemetrySample
                {
                    DeviceId = "disk0", ComponentId = "disk0", SensorId = "disk:nvme", SensorName = "NVMe",
                    Provider = "Sim", Category = ComponentCategory.StorageNvme, PowerWatts = 4.0,
                    MeasurementScope = MeasurementScope.Component, MeasurementType = MeasurementType.Estimated,
                    Confidence = ConfidenceInfo.Medium(), Status = SensorStatus.Ok
                },
                new TelemetrySample
                {
                    DeviceId = "ram0", ComponentId = "ram0", SensorId = "ram:0", SensorName = "RAM",
                    Provider = "Sim", Category = ComponentCategory.Ram, PowerWatts = 6.0,
                    MeasurementScope = MeasurementScope.Component, MeasurementType = MeasurementType.Estimated,
                    Confidence = ConfidenceInfo.Medium(), Status = SensorStatus.Ok
                }
            ]
        };

        var fakeSource = new FakeProcessMetricsSource(
        [
            new ProcessActivityMetric(4, "System", IsSystemProcess: true, CpuPercent: 10.0, GpuPercent: 0.0, DiskBytesPerSec: 1000.0, MemoryMb: 512.0),
            new ProcessActivityMetric(1001, "game.exe", IsSystemProcess: false, CpuPercent: 60.0, GpuPercent: 80.0, DiskBytesPerSec: 5000.0, MemoryMb: 4096.0),
            new ProcessActivityMetric(1002, "chrome.exe", IsSystemProcess: false, CpuPercent: 30.0, GpuPercent: 20.0, DiskBytesPerSec: 4000.0, MemoryMb: 2048.0)
        ]);

        var profiler = new AppEnergyProfiler(fakeSource);
        var result = await profiler.SampleProcessesAsync(breakdown, TimeSpan.FromSeconds(10));

        double sumApps = result.Apps.Sum(a => a.AttributedWatts);
        double conserved = sumApps + result.SystemBackgroundWatts + result.UnallocatedWatts;

        Assert.Equal(breakdown.PPcAcWatts, conserved, precision: 9);
        Assert.True(result.SystemBackgroundWatts > 0.0);
        Assert.True(result.UnallocatedWatts >= 0.0);
        Assert.Equal("game.exe", result.Apps[0].ProcessName);
    }

    [Fact]
    public async Task ReportExporter_GeneratesValidCsvBomJsonXlsxAndVietnamesePdf()
    {
        var t0 = new DateTimeOffset(2026, 11, 15, 0, 0, 0, TimeSpan.Zero);
        var seed = EvnReferenceSeeds.CreateDecision2892ReferenceSeed();
        var billing = new VietnamBillingEngine().CalculateCost(new BillingInput
        {
            CycleStartDate = new DateOnly(2026, 11, 1),
            CycleEndDate = new DateOnly(2026, 11, 30),
            TotalPcEnergyKwh = 150m,
            CalculationMode = BillingCalculationMode.EvnProgressive,
            Schedule = seed,
            IncludeVat = true
        });

        var report = new PeriodAnalyticsReport(
            t0,
            t0.AddDays(1),
            new DateOnly(2026, 11, 1),
            new DateOnly(2026, 11, 30),
            new TimelineSeriesResult(
                [new RollupBucket(t0, 150.0, 120.0, 210.0, 3600.0, 10_000m, seed.VersionId, 60)],
                Array.Empty<EnergyGapRecord>(),
                TotalEnergyKwh: 3.6,
                AvgWatts: 150.0,
                PeakWatts: 210.0,
                EstimatedCostVnd: 10_000m),
            [new AppEnergySample(t0, "Code.exe", 4242, 12.5, 4.0, 2048.0, 900.0, 32.0, 320.0)],
            billing,
            TimeSpan.Zero);

        var exporter = new ReportExporter();

        var csvPath = Path.Combine(_tempDir, "report.csv");
        var jsonPath = Path.Combine(_tempDir, "report.json");
        var xlsxPath = Path.Combine(_tempDir, "report.xlsx");
        var pdfPath = Path.Combine(_tempDir, "report.pdf");

        await exporter.ExportAsync(new ExportRequest { Format = ExportFormat.Csv, OutputPath = csvPath, Language = "vi-VN", Schedule = seed }, report);
        await exporter.ExportAsync(new ExportRequest { Format = ExportFormat.Json, OutputPath = jsonPath, Language = "vi-VN", Schedule = seed }, report);
        await exporter.ExportAsync(new ExportRequest { Format = ExportFormat.ExcelXlsx, OutputPath = xlsxPath, Language = "vi-VN", Schedule = seed }, report);
        await exporter.ExportAsync(new ExportRequest { Format = ExportFormat.Pdf, OutputPath = pdfPath, Language = "vi-VN", Schedule = seed }, report);

        // CSV starts with UTF-8 BOM
        var csvBytes = await File.ReadAllBytesAsync(csvPath);
        Assert.True(csvBytes.Length > 20 && csvBytes[0] == 0xEF && csvBytes[1] == 0xBB && csvBytes[2] == 0xBF);

        // JSON valid & contains tariff version
        var jsonText = await File.ReadAllTextAsync(jsonPath);
        Assert.Contains(seed.VersionId, jsonText);

        // XLSX non-empty zip signature PK
        var xlsxBytes = await File.ReadAllBytesAsync(xlsxPath);
        Assert.True(xlsxBytes.Length > 500 && xlsxBytes[0] == (byte)'P' && xlsxBytes[1] == (byte)'K');

        // PDF starts with %PDF-
        var pdfBytes = await File.ReadAllBytesAsync(pdfPath);
        Assert.True(pdfBytes.Length > 1000 && Encoding.ASCII.GetString(pdfBytes, 0, 5) == "%PDF-");
    }

    [Fact]
    public async Task NotificationService_EnforcesAntiSpamCooldownsAndGraceWindows()
    {
        var sink = new RecordingAlertSink();
        var clockUtc = new DateTimeOffset(2026, 11, 15, 14, 0, 0, TimeSpan.Zero);
        var svc = new NotificationService([sink], () => clockUtc);

        var policy = new AlertPolicy
        {
            MonthlyBudgetVnd = 200_000m,
            MonthlyBudgetKwh = 100.0,
            PowerSpikeWatts = 400.0,
            SpikeDurationSeconds = 10,
            SensorDisconnectGraceSeconds = 15,
            CooldownMinutes = 30
        };

        var billing85Pct = new BillingResult
        {
            CycleStartDate = new DateOnly(2026, 11, 1),
            CycleEndDate = new DateOnly(2026, 11, 30),
            TotalPcEnergyKwh = 85m,
            TotalCostIncVatVnd = 170_000m
        };

        var normalBreakdown = new PowerBreakdown
        {
            TimestampUtc = clockUtc,
            PTotalWatts = 200.0,
            OverallConfidence = ConfidenceInfo.High()
        };

        // First trigger fires Budget80
        var first = await svc.EvaluateAlertsAsync(normalBreakdown, billing85Pct, Array.Empty<SensorCapabilityEntry>(), policy);
        Assert.Single(first, a => a.Kind == AlertKind.Budget80);

        // Within 30m cooldown (10m later) -> suppressed by anti-spam cooldown
        var suppressed = await svc.EvaluateAlertsAsync(normalBreakdown with { TimestampUtc = clockUtc.AddMinutes(10) }, billing85Pct, Array.Empty<SensorCapabilityEntry>(), policy);
        Assert.Empty(suppressed);

        // After 31m -> cooldown expired, Budget80 fires again
        var refired = await svc.EvaluateAlertsAsync(normalBreakdown with { TimestampUtc = clockUtc.AddMinutes(31) }, billing85Pct, Array.Empty<SensorCapabilityEntry>(), policy);
        Assert.Single(refired, a => a.Kind == AlertKind.Budget80);
        Assert.Equal(2, sink.Received.Count);
    }

    [Fact]
    public async Task EvnReferenceSeeds_OfficialTariffUrls_StartsWithExactThreeUrlsAndAllAllowedByUpdater()
    {
        var urls = EvnReferenceSeeds.OfficialTariffUrls;
        Assert.True(urls.Length >= 3);
        Assert.Equal("https://baochinhphu.vn/chi-tiet-bieu-gia-ban-le-dien-moi-ap-dung-tu-ngay-1-11-2026-102261104104434646.htm", urls[0]);
        Assert.Equal("https://www.evn.com.vn/vi-VN/news-l/Gia-dien-60-28", urls[1]);
        Assert.Equal("https://cskh.evnspc.vn/TraCuu/ThongTinGiaDien", urls[2]);

        var requestedUrls = new List<string>();
        using var http = new HttpClient(new MockHttpHandler(req =>
        {
            requestedUrls.Add(req.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        using var updater = new EvnTariffUpdater(
            new TariffUpdaterOptions
            {
                OfficialUrls = urls,
                MaxRetriesPerSource = 0,
                InitialBackoff = TimeSpan.Zero,
                CacheFilePath = Path.Combine(_tempDir, "official_allowlist_cache.json")
            },
            httpClient: http);

        var outcome = await updater.CheckForUpdatesAsync(force: true);
        Assert.Equal(TariffUpdateStatus.OfflineCachedFallback, outcome.Status);
        Assert.Equal(urls.Length, requestedUrls.Count);
        for (int i = 0; i < urls.Length; i++)
        {
            Assert.Equal(new Uri(urls[i]).ToString(), requestedUrls[i]);
        }
    }

    [Fact]
    public async Task SqliteTelemetryDatabase_CheckpointWalAsync_ExecutesCleanlyAfterWalWrites()
    {
        var dbPath = Path.Combine(_tempDir, "wal_checkpoint.db");
        await using var db = new SqliteTelemetryDatabase(dbPath);
        await db.InitializeAsync();

        var t0 = new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
        var batch = Enumerable.Range(0, 20)
            .Select(i => MakeDbRow(t0.AddSeconds(i), 160.0 + i, 0.002, 5.0m))
            .ToList();
        await db.InsertSampleBatchAsync(batch);

        await db.CheckpointWalAsync();

        SqliteConnection.ClearAllPools();
        var walPath = dbPath + "-wal";
        if (File.Exists(walPath))
        {
            Assert.Equal(0L, new FileInfo(walPath).Length);
        }

        var integrity = await db.RunIntegrityCheckAsync();
        Assert.True(integrity.Passed);

        var summary = await db.GetSummaryAsync(t0.AddMinutes(-1), t0.AddMinutes(5));
        Assert.Equal(20 * 0.002, summary.TotalEnergyKwh, precision: 6);
    }

    [Fact]
    public void ForecastCycleAndYear_ExcludesPreInstallDaysAndSetsHasSufficientData()
    {
        var forecaster = new EnergyForecasterAndSimulator(new VietnamBillingEngine());
        var tariff = EvnReferenceSeeds.CreateDecision2892ReferenceSeed();
        var cycleStart = new DateOnly(2026, 12, 1);
        var cycleEnd = new DateOnly(2026, 12, 31);
        var installDate = new DateOnly(2026, 12, 19);

        // Day 1 of install: 0.489 kWh over 8.5 valid hours on Dec 19.
        // Pre-install days Dec 1..18 MUST NOT be counted as 0 kWh in the rate denominator.
        var day1Forecast = forecaster.ForecastCycleAndYear(
            energySoFarKwh: 0.489m,
            cycleStartDate: cycleStart,
            cycleEndDate: cycleEnd,
            asOfDate: installDate,
            schedule: tariff,
            firstTelemetryDateInCycle: installDate,
            validTelemetryHours: 8.5,
            validTelemetryDays: 1);

        Assert.False(day1Forecast.HasSufficientData);
        Assert.Equal(installDate, day1Forecast.EffectiveStartDate);
        Assert.Equal(1, day1Forecast.ValidTelemetryDays);
        Assert.Equal(8.5, day1Forecast.ValidTelemetryHours, precision: 2);
        // Active rate = 0.489 / 1 day, remaining 12 days => 0.489 + 0.489 * 12 = 6.3570 kWh (not ~0.8 kWh)
        Assert.Equal(6.3570m, day1Forecast.ProjectedMonthKwh);

        // Also when pre-install zero slices exist without explicit firstTelemetryDateInCycle
        var slicesWithPreInstallZeros = Enumerable.Range(0, 19)
            .Select(i => new DailyEnergySlice(cycleStart.AddDays(i), i == 18 ? 0.489m : 0m))
            .ToList();
        var sliceInferred = forecaster.ForecastCycleAndYear(
            energySoFarKwh: 0.489m,
            cycleStartDate: cycleStart,
            cycleEndDate: cycleEnd,
            asOfDate: installDate,
            schedule: tariff,
            recentDailySlices: slicesWithPreInstallZeros);

        Assert.False(sliceInferred.HasSufficientData);
        Assert.Equal(installDate, sliceInferred.EffectiveStartDate);
        Assert.Equal(6.3570m, sliceInferred.ProjectedMonthKwh);

        // After 3 active days (30h), HasSufficientData becomes true
        var day3Forecast = forecaster.ForecastCycleAndYear(
            energySoFarKwh: 3.0m,
            cycleStartDate: cycleStart,
            cycleEndDate: cycleEnd,
            asOfDate: new DateOnly(2026, 12, 21),
            schedule: tariff,
            firstTelemetryDateInCycle: installDate,
            validTelemetryHours: 30.0,
            validTelemetryDays: 3);

        Assert.True(day3Forecast.HasSufficientData);
        Assert.Equal(13.0m, day3Forecast.ProjectedMonthKwh);
    }

    [Fact]
    public async Task TariffHtmlParser_EvnSpcJsBlockAndBoundedTier1_ParsesDecision2892WithFailClosedValidation()
    {
        const string evnSpcHtml = """
            <html>
            <head><title>Thông tin giá điện - EVNSPC</title></head>
            <body>
              <div>Quyết định 2892/QĐ-BCT áp dụng từ ngày 01/11/2026 (Thuế GTGT 8%)</div>
              <script>
                var tariffGroups = [
                  {
                    oldGroup: "Giá bán lẻ điện sinh hoạt",
                    newGroup: "Giá bán lẻ điện cho sinh hoạt",
                    rows: [
                      { oldDesc: "Bậc 1: Cho kWh từ 0 - 50", oldPrice: "1.893", newDesc: "Bậc 1: Cho kWh đến 100", newPrice: "1.901" },
                      { oldDesc: "Bậc 2: Cho kWh từ 51 - 100", oldPrice: "1.956", newDesc: "Bậc 2: Cho kWh từ 101 - 200", newPrice: "2.289" },
                      { oldDesc: "Bậc 3: Cho kWh từ 101 - 200", oldPrice: "2.271", newDesc: "Bậc 3: Cho kWh từ 201 - 400", newPrice: "2.894" },
                      { oldDesc: "Bậc 4: Cho kWh từ 201 - 300", oldPrice: "2.860", newDesc: "Bậc 4: Cho kWh từ 401 - 700", newPrice: "3.456" },
                      { oldDesc: "Bậc 5: Cho kWh từ 301 - 400", oldPrice: "3.197", newDesc: "Bậc 5: Cho kWh từ 701 trở lên", newPrice: "3.844" }
                    ]
                  }
                ];
              </script>
            </body>
            </html>
            """;

        var fetchedUtc = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var parsed = TariffHtmlParser.TryParseOfficialHtml(evnSpcHtml, EvnReferenceSeeds.OfficialTariffUrls[2], fetchedUtc);
        Assert.NotNull(parsed);
        Assert.True(parsed!.VerifiedFromOfficialWeb);
        Assert.Equal(TariffSourceKind.OfficialWebVerified, parsed.SourceKind);
        Assert.Equal(0.08m, parsed.VatRate);
        Assert.Equal(new DateTimeOffset(2026, 10, 31, 17, 0, 0, TimeSpan.Zero), parsed.EffectiveFromUtc);
        Assert.Equal(5, parsed.Tiers.Count);
        Assert.Equal(0m, parsed.Tiers[0].FromKwhInclusive);
        Assert.Equal(100m, parsed.Tiers[0].ToKwhExclusive);
        Assert.Equal(1901m, parsed.Tiers[0].UnitPriceExVatVnd);
        Assert.Equal(3844m, parsed.Tiers[4].UnitPriceExVatVnd);
        Assert.Contains("2892/QĐ-BCT", parsed.DecisionTitle);

        // Verify EvnTariffUpdater skips image-only urls[0..1] and verifies urls[2]
        using var http = new HttpClient(new MockHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("cskh.evnspc.vn", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(evnSpcHtml, Encoding.UTF8, "text/html")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body><img src='bieu-gia.png'/></body></html>", Encoding.UTF8, "text/html")
            };
        }));

        using var updater = new EvnTariffUpdater(
            new TariffUpdaterOptions
            {
                OfficialUrls = EvnReferenceSeeds.OfficialTariffUrls.Take(3).ToArray(),
                MaxRetriesPerSource = 0,
                InitialBackoff = TimeSpan.Zero,
                CacheFilePath = Path.Combine(_tempDir, "evnspc_cache.json")
            },
            httpClient: http);

        var outcome = await updater.CheckForUpdatesAsync(force: true);
        Assert.Equal(TariffUpdateStatus.Updated, outcome.Status);
        Assert.True(updater.ActiveSchedule.VerifiedFromOfficialWeb);
        Assert.Equal(EvnReferenceSeeds.OfficialTariffUrls[2], updater.ActiveSchedule.SourceUrl);
    }

    [Fact]
    public void TariffHtmlParser_EvnSpcTwoBlockRetailAndWholesale_SelectsRetailRatesFirstMatchWins()
    {
        const string evnSpcMultiBlockHtml = """
            <html>
            <head><title>Thông tin giá điện - EVNSPC</title></head>
            <body>
              <div>Quyết định 2892/QĐ-BCT áp dụng từ ngày 01/11/2026 (Thuế GTGT 8%)</div>
              <script>
                var tariffGroups = [
                  {
                    oldGroup: "Giá bán lẻ điện sinh hoạt",
                    newGroup: "Giá bán lẻ điện cho sinh hoạt",
                    rows: [
                      { oldDesc: "Bậc 1: Cho kWh từ 0 - 50", oldPrice: 1893, newDesc: "Bậc 1: Cho kWh đến 100", newPrice: 1901 },
                      { oldDesc: "Bậc 2: Cho kWh từ 51 - 100", oldPrice: 1956, newDesc: "Bậc 2: Cho kWh từ 101 - 200", newPrice: 2289 },
                      { oldDesc: "Bậc 3: Cho kWh từ 101 - 200", oldPrice: 2271, newDesc: "Bậc 3: Cho kWh từ 201 - 400", newPrice: 2894 },
                      { oldDesc: "Bậc 4: Cho kWh từ 201 - 300", oldPrice: 2860, newDesc: "Bậc 4: Cho kWh từ 401 - 700", newPrice: 3456 },
                      { oldDesc: "Bậc 5: Cho kWh từ 301 - 400", oldPrice: 3197, newDesc: "Bậc 5: Cho kWh từ 701 trở lên", newPrice: 3844 }
                    ]
                  },
                  {
                    oldGroup: "Giá bán lẻ điện sinh hoạt dùng công tơ thẻ trả trước",
                    newGroup: "Giá bán lẻ điện sinh hoạt dùng công tơ thẻ trả trước",
                    rows: [
                      { oldDesc: "Bậc 1: Cho kWh đến 100", oldPrice: 2500, newDesc: "Bậc 1: Cho kWh đến 100", newPrice: 2500 },
                      { oldDesc: "Bậc 2: Cho kWh từ 101 - 200", oldPrice: 2600, newDesc: "Bậc 2: Cho kWh từ 101 - 200", newPrice: 2600 },
                      { oldDesc: "Bậc 3: Cho kWh từ 201 - 400", oldPrice: 2700, newDesc: "Bậc 3: Cho kWh từ 201 - 400", newPrice: 2700 },
                      { oldDesc: "Bậc 4: Cho kWh từ 401 - 700", oldPrice: 2800, newDesc: "Bậc 4: Cho kWh từ 401 - 700", newPrice: 2800 },
                      { oldDesc: "Bậc 5: Cho kWh từ 701 trở lên", oldPrice: 2900, newDesc: "Bậc 5: Cho kWh từ 701 trở lên", newPrice: 2900 }
                    ]
                  },
                  {
                    oldGroup: "Giá bán buôn điện sinh hoạt",
                    newGroup: "Giá bán điện cho mục đích sinh hoạt",
                    rows: [
                      { oldDesc: "Bậc 1: Cho kWh từ 0 - 50", oldPrice: 1500, newDesc: "Bậc 1: Cho kWh đến 100", newPrice: 1582 },
                      { oldDesc: "Bậc 2: Cho kWh từ 51 - 100", oldPrice: 1700, newDesc: "Bậc 2: Cho kWh từ 101 - 200", newPrice: 1795 },
                      { oldDesc: "Bậc 3: Cho kWh từ 101 - 200", oldPrice: 2100, newDesc: "Bậc 3: Cho kWh từ 201 - 400", newPrice: 2236 },
                      { oldDesc: "Bậc 4: Cho kWh từ 201 - 300", oldPrice: 2600, newDesc: "Bậc 4: Cho kWh từ 401 - 700", newPrice: 2754 },
                      { oldDesc: "Bậc 5: Cho kWh từ 301 - 400", oldPrice: 3000, newDesc: "Bậc 5: Cho kWh từ 701 trở lên", newPrice: 3142 }
                    ]
                  }
                ];
              </script>
              <section>
                <h2>Giá bán điện cho mục đích sinh hoạt (bán buôn nông thôn)</h2>
                <table>
                  <tr><td>Bậc 1: Cho kWh đến 100</td><td>1.582</td></tr>
                  <tr><td>Bậc 2: Cho kWh từ 101 - 200</td><td>1.795</td></tr>
                  <tr><td>Bậc 3: Cho kWh từ 201 - 400</td><td>2.236</td></tr>
                  <tr><td>Bậc 4: Cho kWh từ 401 - 700</td><td>2.754</td></tr>
                  <tr><td>Bậc 5: Cho kWh từ 701 trở lên</td><td>3.142</td></tr>
                </table>
              </section>
            </body>
            </html>
            """;

        var fetchedUtc = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var parsed = TariffHtmlParser.TryParseOfficialHtml(evnSpcMultiBlockHtml, EvnReferenceSeeds.OfficialTariffUrls[2], fetchedUtc);
        Assert.NotNull(parsed);
        Assert.True(parsed!.VerifiedFromOfficialWeb);
        Assert.Equal(TariffSourceKind.OfficialWebVerified, parsed.SourceKind);
        Assert.Equal(new[] { 1901m, 2289m, 2894m, 3456m, 3844m }, parsed.Tiers.Select(t => t.UnitPriceExVatVnd).ToArray());

        // Plain-HTML fallback (no JS block) with retail table followed by secondary wholesale table:
        // first-match-wins (TryAdd) must keep retail rates instead of overwriting with wholesale.
        const string plainHtmlTwoTables = """
            <html><body>
              <h1>Quyết định 2892/QĐ-BCT áp dụng từ 01/11/2026 (VAT 8%)</h1>
              <h2>Giá bán lẻ điện sinh hoạt</h2>
              <table>
                <tr><td>Bậc 1: Cho kWh từ 0 - 100</td><td>1.901</td></tr>
                <tr><td>Bậc 2: Cho kWh từ 101 - 200</td><td>2.289</td></tr>
                <tr><td>Bậc 3: Cho kWh từ 201 - 400</td><td>2.894</td></tr>
                <tr><td>Bậc 4: Cho kWh từ 401 - 700</td><td>3.456</td></tr>
                <tr><td>Bậc 5: Cho kWh từ 701 trở lên</td><td>3.844</td></tr>
              </table>
              <h2>Giá bán buôn điện sinh hoạt</h2>
              <table>
                <tr><td>Bậc 1: Cho kWh từ 0 - 100</td><td>1.582</td></tr>
                <tr><td>Bậc 2: Cho kWh từ 101 - 200</td><td>1.795</td></tr>
                <tr><td>Bậc 3: Cho kWh từ 201 - 400</td><td>2.236</td></tr>
                <tr><td>Bậc 4: Cho kWh từ 401 - 700</td><td>2.754</td></tr>
                <tr><td>Bậc 5: Cho kWh từ 701 trở lên</td><td>3.142</td></tr>
              </table>
            </body></html>
            """;

        var parsedPlain = TariffHtmlParser.TryParseOfficialHtml(plainHtmlTwoTables, "https://www.evn.com.vn/test", fetchedUtc);
        Assert.NotNull(parsedPlain);
        Assert.Equal(new[] { 1901m, 2289m, 2894m, 3456m, 3844m }, parsedPlain!.Tiers.Select(t => t.UnitPriceExVatVnd).ToArray());

        // Wholesale/prepaid JS blocks placed BEFORE retail block: group filter still selects retail.
        const string wholesaleBeforeRetailJs = """
            <html><body>
              <div>Quyết định 2892/QĐ-BCT áp dụng từ ngày 01/11/2026 (Thuế GTGT 8%)</div>
              <script>
                var tariffGroups = [
                  {
                    oldGroup: "Giá bán buôn điện sinh hoạt",
                    newGroup: "Giá bán điện cho mục đích sinh hoạt",
                    rows: [
                      { newDesc: "Bậc 1: Cho kWh đến 100", newPrice: 1582 },
                      { newDesc: "Bậc 2: Cho kWh từ 101 - 200", newPrice: 1795 },
                      { newDesc: "Bậc 3: Cho kWh từ 201 - 400", newPrice: 2236 },
                      { newDesc: "Bậc 4: Cho kWh từ 401 - 700", newPrice: 2754 },
                      { newDesc: "Bậc 5: Cho kWh từ 701 trở lên", newPrice: 3142 }
                    ]
                  },
                  {
                    oldGroup: "Giá bán lẻ điện sinh hoạt",
                    newGroup: "Giá bán lẻ điện cho sinh hoạt",
                    rows: [
                      { newDesc: "Bậc 1: Cho kWh đến 100", newPrice: 1901 },
                      { newDesc: "Bậc 2: Cho kWh từ 101 - 200", newPrice: 2289 },
                      { newDesc: "Bậc 3: Cho kWh từ 201 - 400", newPrice: 2894 },
                      { newDesc: "Bậc 4: Cho kWh từ 401 - 700", newPrice: 3456 },
                      { newDesc: "Bậc 5: Cho kWh từ 701 trở lên", newPrice: 3844 }
                    ]
                  }
                ];
              </script>
            </body></html>
            """;

        var parsedReverse = TariffHtmlParser.TryParseOfficialHtml(wholesaleBeforeRetailJs, EvnReferenceSeeds.OfficialTariffUrls[2], fetchedUtc);
        Assert.NotNull(parsedReverse);
        Assert.Equal(new[] { 1901m, 2289m, 2894m, 3456m, 3844m }, parsedReverse!.Tiers.Select(t => t.UnitPriceExVatVnd).ToArray());
    }

    [Fact]
    public void TariffHtmlParser_EdgeCases_EntityEncodedJs_WholesaleOnlyRejection_And5TierPreference()
    {
        var fetchedUtc = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        // 1) HTML-entity-encoded JS group names ("Gi&#225; b&#225;n l&#7867;...") must still select retail 5 tiers
        const string entityEncodedJsHtml = """
            <html><body>
              <div>Quyết định 2892/QĐ-BCT áp dụng từ ngày 01/11/2026 (Thuế GTGT 8%)</div>
              <script>
                var tariffGroups = [
                  {
                    oldGroup: "Gi&#225; b&#225;n l&#7867; &#273;i&#7879;n sinh ho&#7841;t",
                    newGroup: "Gi&#225; b&#225;n l&#7867; &#273;i&#7879;n cho sinh ho&#7841;t",
                    rows: [
                      { newDesc: "Bậc 1: Cho kWh đến 100", newPrice: 1901 },
                      { newDesc: "Bậc 2: Cho kWh từ 101 - 200", newPrice: 2289 },
                      { newDesc: "Bậc 3: Cho kWh từ 201 - 400", newPrice: 2894 },
                      { newDesc: "Bậc 4: Cho kWh từ 401 - 700", newPrice: 3456 },
                      { newDesc: "Bậc 5: Cho kWh từ 701 trở lên", newPrice: 3844 }
                    ]
                  },
                  {
                    oldGroup: "Giá bán buôn điện sinh hoạt",
                    newGroup: "Giá bán điện cho mục đích sinh hoạt",
                    rows: [
                      { newDesc: "Bậc 1: Cho kWh đến 100", newPrice: 1582 },
                      { newDesc: "Bậc 2: Cho kWh từ 101 - 200", newPrice: 1795 },
                      { newDesc: "Bậc 3: Cho kWh từ 201 - 400", newPrice: 2236 },
                      { newDesc: "Bậc 4: Cho kWh từ 401 - 700", newPrice: 2754 },
                      { newDesc: "Bậc 5: Cho kWh từ 701 trở lên", newPrice: 3142 }
                    ]
                  }
                ];
              </script>
            </body></html>
            """;

        var parsedEntity = TariffHtmlParser.TryParseOfficialHtml(entityEncodedJsHtml, EvnReferenceSeeds.OfficialTariffUrls[2], fetchedUtc);
        Assert.NotNull(parsedEntity);
        Assert.Equal(new[] { 1901m, 2289m, 2894m, 3456m, 3844m }, parsedEntity!.Tiers.Select(t => t.UnitPriceExVatVnd).ToArray());

        // 2) Wholesale-only plain-HTML table (no "bán lẻ") must be rejected (null)
        const string wholesaleOnlyPlainHtml = """
            <html><body>
              <h1>Quyết định 2892/QĐ-BCT áp dụng từ 01/11/2026 (VAT 8%)</h1>
              <h2>Giá bán điện cho mục đích sinh hoạt</h2>
              <table>
                <tr><td>Bậc 1: Cho kWh từ 0 - 100</td><td>1.582</td></tr>
                <tr><td>Bậc 2: Cho kWh từ 101 - 200</td><td>1.795</td></tr>
                <tr><td>Bậc 3: Cho kWh từ 201 - 400</td><td>2.236</td></tr>
                <tr><td>Bậc 4: Cho kWh từ 401 - 700</td><td>2.754</td></tr>
                <tr><td>Bậc 5: Cho kWh từ 701 trở lên</td><td>3.142</td></tr>
              </table>
            </body></html>
            """;

        Assert.Null(TariffHtmlParser.TryParseOfficialHtml(wholesaleOnlyPlainHtml, "https://www.evn.com.vn/wholesale", fetchedUtc));

        // 3) Plain-HTML wholesale section BEFORE retail section must prioritize the retail section
        const string wholesaleBeforeRetailPlainHtml = """
            <html><body>
              <h1>Quyết định 2892/QĐ-BCT áp dụng từ 01/11/2026 (VAT 8%)</h1>
              <h2>Giá bán buôn điện sinh hoạt</h2>
              <table>
                <tr><td>Bậc 1: Cho kWh từ 0 - 100</td><td>1.582</td></tr>
                <tr><td>Bậc 2: Cho kWh từ 101 - 200</td><td>1.795</td></tr>
                <tr><td>Bậc 3: Cho kWh từ 201 - 400</td><td>2.236</td></tr>
                <tr><td>Bậc 4: Cho kWh từ 401 - 700</td><td>2.754</td></tr>
                <tr><td>Bậc 5: Cho kWh từ 701 trở lên</td><td>3.142</td></tr>
              </table>
              <h2>Giá bán lẻ điện cho sinh hoạt</h2>
              <table>
                <tr><td>Bậc 1: Cho kWh từ 0 - 100</td><td>1.901</td></tr>
                <tr><td>Bậc 2: Cho kWh từ 101 - 200</td><td>2.289</td></tr>
                <tr><td>Bậc 3: Cho kWh từ 201 - 400</td><td>2.894</td></tr>
                <tr><td>Bậc 4: Cho kWh từ 401 - 700</td><td>3.456</td></tr>
                <tr><td>Bậc 5: Cho kWh từ 701 trở lên</td><td>3.844</td></tr>
              </table>
            </body></html>
            """;

        var parsedPlainPrioritized = TariffHtmlParser.TryParseOfficialHtml(wholesaleBeforeRetailPlainHtml, "https://www.evn.com.vn/test", fetchedUtc);
        Assert.NotNull(parsedPlainPrioritized);
        Assert.Equal(new[] { 1901m, 2289m, 2894m, 3456m, 3844m }, parsedPlainPrioritized!.Tiers.Select(t => t.UnitPriceExVatVnd).ToArray());

        // 4) 6-tier legacy retail JS block before 5-tier current retail JS block must prefer the 5-tier block
        const string legacy6TierBefore5TierJs = """
            <html><body>
              <div>Quyết định 2892/QĐ-BCT áp dụng từ ngày 01/11/2026 (Thuế GTGT 8%)</div>
              <script>
                var tariffGroups = [
                  {
                    oldGroup: "Giá bán lẻ điện sinh hoạt (cũ 6 bậc)",
                    newGroup: "Giá bán lẻ điện sinh hoạt (cũ 6 bậc)",
                    rows: [
                      { newDesc: "Bậc 1: Cho kWh từ 0 - 50", newPrice: 1893 },
                      { newDesc: "Bậc 2: Cho kWh từ 51 - 100", newPrice: 1956 },
                      { newDesc: "Bậc 3: Cho kWh từ 101 - 200", newPrice: 2271 },
                      { newDesc: "Bậc 4: Cho kWh từ 201 - 300", newPrice: 2860 },
                      { newDesc: "Bậc 5: Cho kWh từ 301 - 400", newPrice: 3197 },
                      { newDesc: "Bậc 6: Cho kWh từ 401 trở lên", newPrice: 3302 }
                    ]
                  },
                  {
                    oldGroup: "Giá bán lẻ điện sinh hoạt",
                    newGroup: "Giá bán lẻ điện cho sinh hoạt",
                    rows: [
                      { newDesc: "Bậc 1: Cho kWh đến 100", newPrice: 1901 },
                      { newDesc: "Bậc 2: Cho kWh từ 101 - 200", newPrice: 2289 },
                      { newDesc: "Bậc 3: Cho kWh từ 201 - 400", newPrice: 2894 },
                      { newDesc: "Bậc 4: Cho kWh từ 401 - 700", newPrice: 3456 },
                      { newDesc: "Bậc 5: Cho kWh từ 701 trở lên", newPrice: 3844 }
                    ]
                  }
                ];
              </script>
            </body></html>
            """;

        var parsed5TierPreferred = TariffHtmlParser.TryParseOfficialHtml(legacy6TierBefore5TierJs, EvnReferenceSeeds.OfficialTariffUrls[2], fetchedUtc);
        Assert.NotNull(parsed5TierPreferred);
        Assert.Equal(5, parsed5TierPreferred!.Tiers.Count);
        Assert.Equal(new[] { 1901m, 2289m, 2894m, 3456m, 3844m }, parsed5TierPreferred.Tiers.Select(t => t.UnitPriceExVatVnd).ToArray());
    }

    [Fact]
    public async Task SchemaMigration_V1ToV2_PreservesHistoryAndMigratesOnlyUnconfiguredDefaultPsu()
    {
        // Case 1: Unconfigured V1 550W Bronze PSU + historical telemetry -> migrated to 450W Uncertified, telemetry preserved
        var v1DbPath = Path.Combine(_tempDir, "v1_unconfigured.db");
        await using (var v1Db = new SqliteTelemetryDatabase(v1DbPath))
        {
            await v1Db.InitializeAsync();
            var t0 = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            await v1Db.InsertSampleBatchAsync([MakeDbRow(t0, 150.0, 0.015, 35m)]);

            // Downgrade schema_migrations to v1 & write V1 default 550W Bronze settings
            await using var conn = new SqliteConnection($"Data Source={v1DbPath};Pooling=False");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM schema_migrations WHERE version >= 2;
                INSERT OR REPLACE INTO settings_kv (key, value_json, updated_utc)
                VALUES ('app_settings', @json, @utc);
                """;
            var v1SettingsJson = JsonSerializer.Serialize(new AppSettings
            {
                PowerModel = new PowerModelConfig
                {
                    Psu = new PsuConfig
                    {
                        ModelName = "Generic 550W 80 PLUS Bronze (Uncalibrated Default)",
                        RatedWatts = 550.0,
                        EfficiencyTier = PsuEfficiencyTier.Bronze80Plus,
                        IsUserConfigured = false
                    }
                }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            cmd.Parameters.AddWithValue("@json", v1SettingsJson);
            cmd.Parameters.AddWithValue("@utc", t0.ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
        await using (var migratedDb = new SqliteTelemetryDatabase(v1DbPath))
        {
            await migratedDb.InitializeAsync();
            var settings = await migratedDb.LoadSettingsAsync();
            Assert.False(settings.PowerModel.Psu.IsUserConfigured);
            Assert.Equal(450.0, settings.PowerModel.Psu.RatedWatts, precision: 2);
            Assert.Equal(PsuEfficiencyTier.Uncertified, settings.PowerModel.Psu.EfficiencyTier);
            Assert.True(settings.FirstRunCompleted);

            var summary = await migratedDb.GetSummaryAsync(
                new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
            Assert.Equal(0.015, summary.TotalEnergyKwh, precision: 6);
            Assert.Equal(35m, summary.TotalCostVnd);
        }

        // Case 2: User-configured 650W Gold PSU -> preserved untouched across v1->v2 migration
        var v1ConfiguredDbPath = Path.Combine(_tempDir, "v1_configured.db");
        await using (var conn = new SqliteConnection($"Data Source={v1ConfiguredDbPath};Pooling=False"))
        {
            await using (var initDb = new SqliteTelemetryDatabase(v1ConfiguredDbPath))
            {
                await initDb.InitializeAsync();
            }
            SqliteConnection.ClearAllPools();
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM schema_migrations WHERE version >= 2;
                INSERT OR REPLACE INTO settings_kv (key, value_json, updated_utc)
                VALUES ('app_settings', @json, @utc);
                """;
            var configuredJson = JsonSerializer.Serialize(new AppSettings
            {
                PowerModel = new PowerModelConfig
                {
                    Psu = new PsuConfig
                    {
                        ModelName = "Seasonic 650W Gold",
                        RatedWatts = 650.0,
                        EfficiencyTier = PsuEfficiencyTier.Gold80Plus,
                        IsUserConfigured = true
                    }
                }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            cmd.Parameters.AddWithValue("@json", configuredJson);
            cmd.Parameters.AddWithValue("@utc", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
        await using (var db2 = new SqliteTelemetryDatabase(v1ConfiguredDbPath))
        {
            await db2.InitializeAsync();
            var settings2 = await db2.LoadSettingsAsync();
            Assert.True(settings2.PowerModel.Psu.IsUserConfigured);
            Assert.Equal(650.0, settings2.PowerModel.Psu.RatedWatts, precision: 2);
            Assert.Equal(PsuEfficiencyTier.Gold80Plus, settings2.PowerModel.Psu.EfficiencyTier);
        }
    }

    [Fact]
    public async Task IncrementalRollupWatermark_ConservesEnergyAndCostWithoutDoubleCounting()
    {
        var dbPath = Path.Combine(_tempDir, "incremental_wm.db");
        await using var db = new SqliteTelemetryDatabase(dbPath);
        await db.InitializeAsync();

        var now = new DateTimeOffset(2026, 12, 19, 10, 0, 30, TimeSpan.Zero);
        var m1 = now.AddMinutes(-10);
        var m2 = now.AddMinutes(-5);
        var liveTail = now.AddSeconds(-5); // inside current incomplete minute

        await db.InsertSampleBatchAsync([
            MakeDbRow(m1, 120.0, 0.010, 25m),
            MakeDbRow(m2, 180.0, 0.020, 50m)
        ]);

        await db.MaterializeIncrementalRollupsAsync(now);

        // Insert live tail row after watermark has advanced past m1 and m2
        await db.InsertSampleBatchAsync([MakeDbRow(liveTail, 200.0, 0.005, 12m)]);

        // Calling RunRetentionAndRollupAsync again must never double-count materialized m1/m2
        await db.RunRetentionAndRollupAsync(now, new AppSettings());

        var summary = await db.GetSummaryAsync(now.AddHours(-1), now.AddMinutes(5));
        Assert.Equal(0.035, summary.TotalEnergyKwh, precision: 6);
        Assert.Equal(87m, summary.TotalCostVnd);

        var slices = await db.GetDailyEnergySlicesAsync(new DateOnly(2026, 12, 19), new DateOnly(2026, 12, 19));
        var slice = Assert.Single(slices);
        Assert.Equal(0.035m, slice.PcEnergyKwh);

        var minuteTimeline = await db.GetTimelineAsync(new TimelineQuery(now.AddHours(-1), now.AddMinutes(5), TimelineResolution.Minute));
        Assert.Equal(3, minuteTimeline.Buckets.Count);
        Assert.Equal(0.035, minuteTimeline.TotalEnergyKwh, precision: 6);

        var coverage = await db.GetTelemetryCoverageAsync(now.AddHours(-1), now.AddMinutes(5));
        Assert.NotNull(coverage);
        Assert.Equal(1, coverage!.ValidActiveDays);
        Assert.Equal(new DateOnly(2026, 12, 19), coverage.FirstTelemetryDateInCycle);
        Assert.True(coverage.ValidActiveHours > 0.0);
    }

    [Fact]
    public async Task GetTopAppsAsync_SubDayAndVietnamLocalDay_NeverLeaksEarlierUtcHoursAfterMaterialization()
    {
        var dbPath = Path.Combine(_tempDir, "top_apps_boundary.db");
        await using var db = new SqliteTelemetryDatabase(dbPath);
        await db.InitializeAsync();

        await db.InsertAppSamplesAsync(
        [
            new AppEnergySample(new DateTimeOffset(2026, 12, 19, 1, 0, 0, TimeSpan.Zero), "earlyapp.exe", 101, 10, 0, 0, 200, 20, 10.0),
            new AppEnergySample(new DateTimeOffset(2026, 12, 19, 10, 30, 0, TimeSpan.Zero), "targetapp.exe", 102, 20, 5, 0, 300, 35, 4.0),
            new AppEnergySample(new DateTimeOffset(2026, 12, 19, 17, 30, 0, TimeSpan.Zero), "nextdayvn.exe", 103, 15, 0, 0, 250, 25, 8.0)
        ]);

        // Materialize app_rollups_day without purging raw rows
        await db.MaterializeIncrementalRollupsAsync(new DateTimeOffset(2026, 12, 19, 18, 0, 0, TimeSpan.Zero));

        // 1) 1h sub-day query must return ONLY targetapp.exe (never earlyapp.exe from earlier that UTC day)
        var oneHour = await db.GetTopAppsAsync(
            new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 19, 11, 0, 0, TimeSpan.Zero));
        var onlyTarget = Assert.Single(oneHour);
        Assert.Equal("targetapp.exe", onlyTarget.ProcessName);
        Assert.Equal(4.0, onlyTarget.EnergyWh, precision: 6);

        // 2) Vietnam +07:00 local day (Dec 19 00:00..23:59:59 +07:00 == Dec 18 17:00Z .. Dec 19 16:59:59.999Z)
        var vnDayFrom = new DateTimeOffset(2026, 12, 18, 17, 0, 0, TimeSpan.Zero);
        var vnDayTo = new DateTimeOffset(2026, 12, 19, 16, 59, 59, 999, TimeSpan.Zero);
        var vnDayApps = await db.GetTopAppsAsync(vnDayFrom, vnDayTo);
        Assert.Equal(2, vnDayApps.Count);
        Assert.DoesNotContain(vnDayApps, a => a.ProcessName == "nextdayvn.exe");
        Assert.Equal(14.0, vnDayApps.Sum(a => a.EnergyWh), precision: 6);
    }

    [Fact]
    public async Task GetTimelineAsync_DayResolutionWithVietnamOffset_PreservesEarlyMorningLocalBucketsAndBounds()
    {
        var dbPath = Path.Combine(_tempDir, "timeline_vn_day.db");
        await using var db = new SqliteTelemetryDatabase(dbPath);
        await db.InitializeAsync();

        // 01:00 +07:00 (Dec 18 18:00Z) and 16:00 +07:00 (Dec 19 09:00Z) materialized;
        // 22:00:05 +07:00 (Dec 19 15:00:05Z) remains in raw tail above watermark.
        await db.InsertSampleBatchAsync(
        [
            MakeDbRow(new DateTimeOffset(2026, 12, 18, 18, 0, 0, TimeSpan.Zero), 120.0, 0.050, 100m),
            MakeDbRow(new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero), 180.0, 0.080, 200m)
        ]);
        await db.MaterializeIncrementalRollupsAsync(new DateTimeOffset(2026, 12, 19, 15, 0, 0, TimeSpan.Zero));
        await db.InsertSampleBatchAsync(
        [
            MakeDbRow(new DateTimeOffset(2026, 12, 19, 15, 0, 5, TimeSpan.Zero), 150.0, 0.020, 50m)
        ]);

        var vnDayFrom = new DateTimeOffset(2026, 12, 18, 17, 0, 0, TimeSpan.Zero);
        var vnDayTo = new DateTimeOffset(2026, 12, 19, 16, 59, 59, 999, TimeSpan.Zero);

        var timeline = await db.GetTimelineAsync(new TimelineQuery(vnDayFrom, vnDayTo, TimelineResolution.Day));
        var bucket = Assert.Single(timeline.Buckets);
        Assert.True(bucket.BucketStartUtc >= vnDayFrom && bucket.BucketStartUtc <= vnDayTo);
        Assert.Equal(vnDayFrom, bucket.BucketStartUtc);
        Assert.Equal(0.150, timeline.TotalEnergyKwh, precision: 6);
        Assert.Equal(350m, timeline.EstimatedCostVnd);
    }

    [Fact]
    public async Task SqliteLowRamPragmas_ComponentPruneAndCompactDatabase_ConserveEnergyAndReclaimSpace()
    {
        var dbPath = Path.Combine(_tempDir, "compact_v21.db");
        await using var db = new SqliteTelemetryDatabase(dbPath);
        await db.InitializeAsync();

        // Insert 2 hours of samples with component readings
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        var oldBatch = Enumerable.Range(0, 40)
            .Select(i => MakeDbRow(now.AddHours(-3).AddSeconds(i * 10), 150.0, 0.001, 2.0m))
            .ToList();
        var recentBatch = Enumerable.Range(0, 10)
            .Select(i => MakeDbRow(now.AddMinutes(-20).AddSeconds(i * 10), 160.0, 0.001, 2.0m))
            .ToList();

        await db.InsertSampleBatchAsync(oldBatch);
        await db.InsertSampleBatchAsync(recentBatch);

        // Materialize rollups: older component_samples_raw (> 1h behind watermark) must be pruned
        // while component_rollups_day conserves 100% of energy and recent (< 1h) component rows stay.
        await db.MaterializeIncrementalRollupsAsync(now);

        await using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Mode=ReadOnly"))
        {
            await conn.OpenAsync();
            await using var compCntCmd = conn.CreateCommand();
            compCntCmd.CommandText = "SELECT COUNT(*) FROM component_samples_raw;";
            var remainingCompRows = Convert.ToInt64(await compCntCmd.ExecuteScalarAsync());
            // Only the 10 recent samples' components should remain (old 40 samples pruned)
            Assert.Equal(10, remainingCompRows);

            await using var rollupCmd = conn.CreateCommand();
            rollupCmd.CommandText = "SELECT COALESCE(SUM(sample_count), 0) FROM component_rollups_day;";
            var rolledCompSamples = Convert.ToInt64(await rollupCmd.ExecuteScalarAsync());
            Assert.Equal(50, rolledCompSamples);
        }

        // Verify summary energy & cost are 100% conserved
        var summary = await db.GetSummaryAsync(now.AddHours(-4), now);
        Assert.Equal(50 * 0.001, summary.TotalEnergyKwh, precision: 6);
        Assert.Equal(50 * 2.0m, summary.TotalCostVnd);

        // Verify CompactDatabaseAsync runs VACUUM cleanly, enables incremental auto-vacuum, and passes integrity check
        var (bytesBefore, bytesAfter, ranVacuum) = await db.CompactDatabaseAsync(fullVacuum: true);
        Assert.True(ranVacuum);
        Assert.True(bytesBefore > 0);
        Assert.True(bytesAfter > 0);
        var integrity = await db.RunIntegrityCheckAsync();
        Assert.True(integrity.Passed);

        // Verify native MemoryTrimmer runs cleanly without error
        var trimResult = WattScope.Core.Runtime.MemoryTrimmer.TrimWorkingSet(compactGc: false);
        Assert.True(trimResult.Succeeded);
        Assert.True(trimResult.WorkingSetBeforeBytes > 0);
        Assert.True(trimResult.WorkingSetAfterBytes > 0);
    }
}
