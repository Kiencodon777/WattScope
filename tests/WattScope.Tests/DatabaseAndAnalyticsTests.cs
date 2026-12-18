using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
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
}
