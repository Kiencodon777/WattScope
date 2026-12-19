using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using WattScope.Analytics;
using WattScope.BackgroundService;
using WattScope.BillingEngine;
using WattScope.Calibration;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.Database;
using WattScope.Notifications;
using WattScope.PowerEstimator;
using WattScope.SmartMeter;
using WattScope.TariffUpdater;
using WattScope.Telemetry;
using Xunit;

namespace WattScope.Tests;

public sealed class BackgroundServiceAndIpcTests : IDisposable
{
    private readonly string _tempDir;

    public BackgroundServiceAndIpcTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "WattScopeIpcTests_" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void PipeSecurityAcl_AllowsLocalSystemAdminsAuthenticatedUsersAndDeniesNetworkSid()
    {
        var security = NamedPipeIpcServer.CreateDefaultPipeSecurity();
        var rules = security
            .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);

        Assert.Contains(rules, r =>
            r.IdentityReference.Equals(systemSid) &&
            r.AccessControlType == AccessControlType.Allow &&
            (r.PipeAccessRights & PipeAccessRights.ReadWrite) == PipeAccessRights.ReadWrite);

        Assert.Contains(rules, r =>
            r.IdentityReference.Equals(adminsSid) &&
            r.AccessControlType == AccessControlType.Allow &&
            (r.PipeAccessRights & PipeAccessRights.ReadWrite) == PipeAccessRights.ReadWrite);

        Assert.Contains(rules, r =>
            r.IdentityReference.Equals(authUsersSid) &&
            r.AccessControlType == AccessControlType.Allow &&
            (r.PipeAccessRights & PipeAccessRights.ReadWrite) == PipeAccessRights.ReadWrite);

        Assert.Contains(rules, r =>
            r.IdentityReference.Equals(networkSid) &&
            r.AccessControlType == AccessControlType.Deny);
    }

    [Fact]
    public async Task SingleInstanceMutexGuard_ExcludesConcurrentAcquisitionUntilDisposed()
    {
        var mutexName = @"Local\WattScope.TestMutex." + Guid.NewGuid().ToString("N");

        using (var first = SingleInstanceMutexGuard.TryAcquire(mutexName))
        {
            Assert.True(first.IsAcquired);

            // Must probe from a separate thread because Win32 Mutex is re-entrant on the owning thread.
            var secondAcquired = await Task.Run(() =>
            {
                using var second = SingleInstanceMutexGuard.TryAcquire(mutexName);
                return second.IsAcquired;
            });

            Assert.False(secondAcquired);
        }

        // After disposal of first guard, a subsequent acquisition succeeds.
        var reacquired = await Task.Run(() =>
        {
            using var third = SingleInstanceMutexGuard.TryAcquire(mutexName);
            return third.IsAcquired;
        });

        Assert.True(reacquired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrossSessionSecretStore_RoundtripAndCleanup(bool isServiceMode)
    {
        var secretsPath = Path.Combine(_tempDir, $"secrets_{(isServiceMode ? "svc" : "user")}.dat");
        var store = new CrossSessionSecretStore(isServiceMode: isServiceMode, secretsFilePath: secretsPath);
        var testKey = "wattscope-test-secret-" + Guid.NewGuid().ToString("N");
        const string secretVal = "p@ssword-VNĐ-2026!";

        try
        {
            store.SaveSecret(testKey, secretVal);
            var loaded = store.LoadSecret(testKey);
            Assert.Equal(secretVal, loaded);

            store.DeleteSecret(testKey);
            Assert.Null(store.LoadSecret(testKey));
        }
        finally
        {
            store.DeleteSecret(testKey);
        }
    }

    [Fact]
    public async Task MonitoringHostedService_FullIpcRoundtrip_ServesSnapshotCapabilitiesBillingIntegrityBackupAndSampling()
    {
        var dataDir = Path.Combine(_tempDir, "hostdata");
        var backupDest = Path.Combine(_tempDir, "exported_backup.db");
        var pipeName = "WattScope.TestPipe." + Guid.NewGuid().ToString("N");

        var runtimeOptions = HostRuntimeOptions.Parse(["--user-mode", "--data-dir", dataDir], isWindowsServiceOverride: false);

        var simProvider = new SimulatedSensorProvider(
            "SimHardware",
            priority: 100,
            () =>
            [
                new TelemetrySample
                {
                    DeviceId = "cpu0",
                    ComponentId = "cpu0",
                    SensorId = "cpu:pkg",
                    SensorName = "Simulated CPU Package",
                    Provider = "SimHardware",
                    Category = ComponentCategory.CpuPackage,
                    TimestampUtc = DateTimeOffset.UtcNow,
                    MonotonicTicks = System.Diagnostics.Stopwatch.GetTimestamp(),
                    PowerWatts = 45.0,
                    MeasurementScope = MeasurementScope.CpuPackage,
                    MeasurementType = MeasurementType.HardwareReported,
                    Confidence = ConfidenceInfo.High(),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.Ok
                },
                new TelemetrySample
                {
                    DeviceId = "gpu0",
                    ComponentId = "gpu0",
                    SensorId = "gpu:board",
                    SensorName = "Simulated GPU Board",
                    Provider = "SimHardware",
                    Category = ComponentCategory.GpuBoard,
                    TimestampUtc = DateTimeOffset.UtcNow,
                    MonotonicTicks = System.Diagnostics.Stopwatch.GetTimestamp(),
                    PowerWatts = 30.0,
                    MeasurementScope = MeasurementScope.GpuBoard,
                    MeasurementType = MeasurementType.Estimated,
                    Confidence = ConfidenceInfo.Medium(),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.Ok
                }
            ]);

        await using var db = new SqliteTelemetryDatabase(runtimeOptions.DatabasePath, runtimeOptions.BackupsDirectory);
        using var tariffUpdater = new EvnTariffUpdater(new TariffUpdaterOptions
        {
            OfficialUrls = Array.Empty<string>(),
            CacheFilePath = runtimeOptions.TariffCachePath
        });
        var secretStore = new StubSecretStore();
        var billing = new VietnamBillingEngine();
        var appProfiler = new AppEnergyProfiler(new FakeProcessMetricsSource(
        [
            new ProcessActivityMetric(1234, "simapp.exe", false, 25.0, 15.0, 1024.0, 256.0)
        ]));
        var analytics = new AnalyticsQueryService(db, billing);
        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        using var lifecycle = new SystemLifecycleMonitor();

        using var hostedService = new MonitoringHostedService(
            runtimeOptions,
            simProvider,
            new TelemetryNormalizer(),
            new TopologyAndFaultTracker(),
            new PowerBreakdownEstimator(),
            billing,
            tariffUpdater,
            new CalibrationService(new CalibrationServiceOptions { PersistenceFilePath = runtimeOptions.CalibrationFilePath }),
            db,
            new SmartMeterClientFactory(secretStore),
            secretStore,
            appProfiler,
            new PowerStateDetector(),
            analytics,
            new NotificationService(),
            ipcServer,
            lifecycle);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await hostedService.StartAsync(cts.Token);

        try
        {
            await using var client = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 5000);

            // Wait briefly for IPC server listener to accept connections
            ServiceStatusDto? status = null;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    status = await client.GetServiceStatusAsync(cts.Token);
                    if (status is not null) break;
                }
                catch
                {
                    await Task.Delay(100, cts.Token);
                }
            }

            Assert.NotNull(status);
            Assert.Equal("UserMode", status!.Mode);
            Assert.Equal(runtimeOptions.DatabasePath, status.DatabasePath);
            Assert.Contains("SimHardware", status.ActiveProviders);

            // 1) GetLiveSnapshot
            var snapshot = await client.GetLiveSnapshotAsync(cts.Token);
            Assert.NotNull(snapshot);
            Assert.True(snapshot!.Breakdown.PDcWatts >= 75.0);
            Assert.True(snapshot.Breakdown.PTotalWatts > snapshot.Breakdown.PDcWatts);

            // 2) GetCapabilityMatrix
            var caps = await client.GetCapabilityMatrixAsync(cts.Token);
            Assert.Equal(2, caps.Count);
            Assert.Contains(caps, c => c.Category == ComponentCategory.CpuPackage && c.Availability == SensorAvailability.Available);
            Assert.Contains(caps, c => c.Category == ComponentCategory.GpuBoard && c.Availability == SensorAvailability.EstimatedOnly);

            // 3) GetBillingSummary
            var billingSummary = await client.GetBillingSummaryAsync(cts.Token);
            Assert.NotNull(billingSummary);
            Assert.Equal(BillingCalculationMode.EvnProgressive, billingSummary!.CalculationMode);

            // 4) TriggerIntegrityCheck
            var integrityResp = await client.SendAsync(new IpcRequest(IpcCommands.TriggerIntegrityCheck), cts.Token);
            Assert.True(integrityResp.Success);
            var integrityReport = JsonSerializer.Deserialize<DatabaseIntegrityReport>(
                integrityResp.PayloadJson!,
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true });
            Assert.NotNull(integrityReport);
            Assert.True(integrityReport!.Passed);

            // 5) SetSamplingProfile
            var setOk = await client.SetSamplingProfileAsync(SamplingPolicy.Sec2, cts.Token);
            Assert.True(setOk);
            var updatedStatus = await client.GetServiceStatusAsync(cts.Token);
            Assert.NotNull(updatedStatus);
            Assert.Equal(2000, updatedStatus!.ActiveSampleIntervalMs);

            // 6) ExportBackup
            var backupOk = await client.ExportBackupAsync(backupDest, cts.Token);
            Assert.True(backupOk);
            Assert.True(File.Exists(backupDest));
            Assert.True(new FileInfo(backupDest).Length > 0);
        }
        finally
        {
            await hostedService.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task MonitoringHostedService_SmartMeterOfflineSync_PersistsDeltaAndUpdatesTodayEnergy()
    {
        var dataDir = Path.Combine(_tempDir, "host_smartmeter_sync");
        Directory.CreateDirectory(dataDir);
        var pipeName = "WattScope.SyncTestPipe." + Guid.NewGuid().ToString("N");
        var runtimeOptions = HostRuntimeOptions.Parse(["--user-mode", "--data-dir", dataDir], isWindowsServiceOverride: false);

        // Seed previous persisted smart-meter counter (1,000 Wh) in runtime_state.json
        var prevUtc = DateTimeOffset.UtcNow.AddSeconds(-30);
        await File.WriteAllTextAsync(
            runtimeOptions.RuntimeStatePath,
            JsonSerializer.Serialize(new
            {
                lastSmartMeterCounterWh = 1000.0,
                lastSmartMeterCounterUtc = prevUtc
            }));

        await using var db = new SqliteTelemetryDatabase(runtimeOptions.DatabasePath, runtimeOptions.BackupsDirectory);
        await db.InitializeAsync();
        var seededSettings = new AppSettings
        {
            SmartMeter = new SmartMeterConfig
            {
                Enabled = true,
                ProviderType = SmartMeterProviderType.HomeAssistant,
                PlugScope = SmartMeterPlugScope.PcAcOnly,
                Endpoint = "http://127.0.0.1:8123",
                TopicOrEntityId = "sensor.pc_plug",
                PollIntervalSeconds = 1
            }
        };
        await db.SaveSettingsAsync(seededSettings);

        var simProvider = new SimulatedSensorProvider(
            "SimHardware",
            priority: 100,
            () =>
            [
                new TelemetrySample
                {
                    DeviceId = "cpu0",
                    ComponentId = "cpu0",
                    SensorId = "cpu:pkg",
                    SensorName = "CPU Package",
                    Provider = "SimHardware",
                    Category = ComponentCategory.CpuPackage,
                    TimestampUtc = DateTimeOffset.UtcNow,
                    MonotonicTicks = System.Diagnostics.Stopwatch.GetTimestamp(),
                    PowerWatts = 65.0,
                    MeasurementScope = MeasurementScope.CpuPackage,
                    MeasurementType = MeasurementType.HardwareReported,
                    Confidence = ConfidenceInfo.High(),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.Ok
                }
            ]);

        using var httpClient = new HttpClient(new StaticJsonHttpHandler(
            "{\"state\":\"180.0\",\"attributes\":{\"unit_of_measurement\":\"W\",\"energy_wh\":1500.0,\"friendly_name\":\"PC Plug\"}}"));
        var secretStore = new StubSecretStore();
        using var tariffUpdater = new EvnTariffUpdater(new TariffUpdaterOptions
        {
            OfficialUrls = Array.Empty<string>(),
            CacheFilePath = runtimeOptions.TariffCachePath
        });
        var billing = new VietnamBillingEngine();
        var appProfiler = new AppEnergyProfiler(new FakeProcessMetricsSource(Array.Empty<ProcessActivityMetric>()));
        var analytics = new AnalyticsQueryService(db, billing);
        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        using var lifecycle = new SystemLifecycleMonitor();

        using var hostedService = new MonitoringHostedService(
            runtimeOptions,
            simProvider,
            new TelemetryNormalizer(),
            new TopologyAndFaultTracker(),
            new PowerBreakdownEstimator(),
            billing,
            tariffUpdater,
            new CalibrationService(new CalibrationServiceOptions { PersistenceFilePath = runtimeOptions.CalibrationFilePath }),
            db,
            new SmartMeterClientFactory(secretStore, httpClient),
            secretStore,
            appProfiler,
            new PowerStateDetector(),
            analytics,
            new NotificationService(),
            ipcServer,
            lifecycle);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await hostedService.StartAsync(cts.Token);

        try
        {
            await using var client = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 5000);
            LiveSnapshotDto? snapshot = null;
            for (int attempt = 0; attempt < 30; attempt++)
            {
                try
                {
                    var candidate = await client.GetLiveSnapshotAsync(cts.Token);
                    if (candidate is not null && candidate.TodayEnergyKwh >= 0.49)
                    {
                        snapshot = candidate;
                        break;
                    }
                }
                catch
                {
                }
                await Task.Delay(100, cts.Token);
            }

            Assert.NotNull(snapshot);
            Assert.True(snapshot!.TodayEnergyKwh >= 0.5, $"Expected TodayEnergyKwh >= 0.5 kWh from offline delta, got {snapshot.TodayEnergyKwh}");

            // Confirm the 0.5 kWh (500 Wh) offline delta was durably persisted into SQLite
            var persistedSummary = await db.GetSummaryAsync(prevUtc.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5), cts.Token);
            Assert.True(persistedSummary.TotalEnergyKwh >= 0.5, $"Expected persisted TotalEnergyKwh >= 0.5 kWh in SQLite, got {persistedSummary.TotalEnergyKwh}");
        }
        finally
        {
            await hostedService.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task NamedPipeIpcServer_OversizedLengthPrefixedFrame_DisconnectsCleanlyAndAcceptsSubsequentClient()
    {
        var pipeName = "WattScope.OversizedFrameTest." + Guid.NewGuid().ToString("N");
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

        await using var server = new NamedPipeIpcServer(pipeName);
        await server.StartAsync((req, _) =>
        {
            if (req.Command == IpcCommands.GetServiceStatus)
            {
                var status = new ServiceStatusDto("UserMode", false, "test.db", 5.0, 1000, DateTimeOffset.UtcNow, 1024, ["Sim"]);
                return Task.FromResult(new IpcResponse(true, null, JsonSerializer.Serialize(status, jsonOpts), req.CorrelationId));
            }
            return Task.FromResult(new IpcResponse(false, "Unsupported", null, req.CorrelationId));
        });

        // 1) Send an oversized (> 8 MiB) 4-byte length-prefixed frame header
        await using (var rawPipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await rawPipe.ConnectAsync(3000);
            byte[] header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, 9 * 1024 * 1024);
            await rawPipe.WriteAsync(header);
            await rawPipe.FlushAsync();

            // Server either returns a bounded error frame or closes the pipe cleanly without hanging
            byte[] respHeader = new byte[4];
            int read = await rawPipe.ReadAsync(respHeader);
            if (read == 4)
            {
                int respLen = BinaryPrimitives.ReadInt32LittleEndian(respHeader);
                Assert.InRange(respLen, 1, 64 * 1024);
                byte[] body = new byte[respLen];
                int bodyRead = 0;
                while (bodyRead < respLen)
                {
                    int chunk = await rawPipe.ReadAsync(body.AsMemory(bodyRead, respLen - bodyRead));
                    if (chunk == 0)
                    {
                        break;
                    }
                    bodyRead += chunk;
                }

                if (bodyRead == respLen)
                {
                    var resp = JsonSerializer.Deserialize<IpcResponse>(Encoding.UTF8.GetString(body, 0, bodyRead), jsonOpts);
                    Assert.NotNull(resp);
                    Assert.False(resp!.Success);
                }
            }
        }

        // 2) Subsequent legitimate client still succeeds immediately
        await using var validClient = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 3000);
        var statusDto = await validClient.GetServiceStatusAsync();
        Assert.NotNull(statusDto);
        Assert.Equal("UserMode", statusDto!.Mode);
    }

    [Fact]
    public async Task MonitoringHostedService_PauseResumeRoundtrip_SuspendsSamplingRecordsGapAndDoesNotExtrapolate()
    {
        int pollCount = 0;
        var harness = await StartHostedServiceHarnessAsync(
            "pause_resume",
            SamplingPolicy.Ms500,
            () =>
            {
                Interlocked.Increment(ref pollCount);
                return
                [
                    CreateCpuSample(450.0),
                    CreateGpuSample(150.0)
                ];
            });

        try
        {
            await using var client = new NamedPipeIpcClient(harness.PipeName, connectTimeoutMs: 5000);
            var initialStatus = await WaitForServiceReadyAsync(client, harness.Cts.Token);
            Assert.False(initialStatus.IsMonitoringPaused);

            // Wait until at least 2 polls complete so TodayEnergyKwh > 0 before pausing
            await WaitUntilAsync(() => Volatile.Read(ref pollCount) >= 2, TimeSpan.FromSeconds(5), harness.Cts.Token);
            var prePauseSnap = await client.GetLiveSnapshotAsync(harness.Cts.Token);
            Assert.NotNull(prePauseSnap);
            Assert.False(prePauseSnap!.IsMonitoringPaused);

            Assert.True(await client.PauseMonitoringAsync(harness.Cts.Token));

            var pausedStatus = await client.GetServiceStatusAsync(harness.Cts.Token);
            Assert.NotNull(pausedStatus);
            Assert.True(pausedStatus!.IsMonitoringPaused);

            var pausedSnap = await client.GetLiveSnapshotAsync(harness.Cts.Token);
            Assert.NotNull(pausedSnap);
            Assert.True(pausedSnap!.IsMonitoringPaused);

            int pollsAtPause = Volatile.Read(ref pollCount);
            await Task.Delay(1200, harness.Cts.Token);
            Assert.Equal(pollsAtPause, Volatile.Read(ref pollCount));

            Assert.True(await client.ResumeMonitoringAsync(harness.Cts.Token));

            var resumedStatus = await client.GetServiceStatusAsync(harness.Cts.Token);
            Assert.NotNull(resumedStatus);
            Assert.False(resumedStatus!.IsMonitoringPaused);

            // Wait for at least one post-resume sampling cycle
            await WaitUntilAsync(() => Volatile.Read(ref pollCount) > pollsAtPause, TimeSpan.FromSeconds(5), harness.Cts.Token);
            await WaitUntilAsync(async () =>
            {
                var s = await client.GetLiveSnapshotAsync(harness.Cts.Token);
                return s is not null && !s.IsMonitoringPaused && s.Breakdown.TimestampUtc > pausedSnap.Breakdown.TimestampUtc;
            }, TimeSpan.FromSeconds(5), harness.Cts.Token);

            var timeline = await harness.Database.GetTimelineAsync(
                new TimelineQuery(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5), TimelineResolution.Raw),
                harness.Cts.Token);

            var pauseGap = Assert.Single(timeline.Gaps, g => g.Reason == EnergyGapReason.MonitoringPaused);
            Assert.False(pauseGap.UnmeasuredEstimateFlag);
            Assert.True((pauseGap.EndUtc - pauseGap.StartUtc).TotalMilliseconds >= 1000);

            // Verify no raw samples exist inside the pause interval, and flush + verify first post-resume sample has 0.0 Wh delta (no extrapolation)
            await harness.HostedService.StopAsync(CancellationToken.None);

            await using var verifyDb = new SqliteTelemetryDatabase(harness.Options.DatabasePath, harness.Options.BackupsDirectory);
            var afterStopTimeline = await verifyDb.GetTimelineAsync(
                new TimelineQuery(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5), TimelineResolution.Raw));

            Assert.DoesNotContain(afterStopTimeline.Buckets,
                b => b.BucketStartUtc > pauseGap.StartUtc.AddMilliseconds(50) && b.BucketStartUtc < pauseGap.EndUtc.AddMilliseconds(-50));

            var firstPostResumeBucket = afterStopTimeline.Buckets
                .Where(b => b.BucketStartUtc >= pauseGap.EndUtc.AddMilliseconds(-50))
                .OrderBy(b => b.BucketStartUtc)
                .FirstOrDefault();
            Assert.NotNull(firstPostResumeBucket);
            Assert.Equal(0.0, firstPostResumeBucket!.EnergyWh, precision: 6);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    public async Task MonitoringHostedService_SetSamplingProfileWhilePaused_PreservesPausedStateUntilResume()
    {
        int pollCount = 0;
        var harness = await StartHostedServiceHarnessAsync(
            "pause_profile",
            SamplingPolicy.Sec1,
            () =>
            {
                Interlocked.Increment(ref pollCount);
                return [CreateCpuSample(45.0)];
            });

        try
        {
            await using var client = new NamedPipeIpcClient(harness.PipeName, connectTimeoutMs: 5000);
            await WaitForServiceReadyAsync(client, harness.Cts.Token);

            Assert.True(await client.PauseMonitoringAsync(harness.Cts.Token));
            int pollsAtPause = Volatile.Read(ref pollCount);

            Assert.True(await client.SetSamplingProfileAsync(SamplingPolicy.Ms500, harness.Cts.Token));

            var statusAfterProfile = await client.GetServiceStatusAsync(harness.Cts.Token);
            Assert.NotNull(statusAfterProfile);
            Assert.True(statusAfterProfile!.IsMonitoringPaused);
            Assert.Equal(500, statusAfterProfile.ActiveSampleIntervalMs);

            await Task.Delay(1100, harness.Cts.Token);
            Assert.Equal(pollsAtPause, Volatile.Read(ref pollCount));

            Assert.True(await client.ResumeMonitoringAsync(harness.Cts.Token));
            var statusAfterResume = await client.GetServiceStatusAsync(harness.Cts.Token);
            Assert.NotNull(statusAfterResume);
            Assert.False(statusAfterResume!.IsMonitoringPaused);

            await WaitUntilAsync(() => Volatile.Read(ref pollCount) > pollsAtPause, TimeSpan.FromSeconds(5), harness.Cts.Token);
            var timeline = await harness.Database.GetTimelineAsync(
                new TimelineQuery(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5), TimelineResolution.Raw),
                harness.Cts.Token);
            Assert.Contains(timeline.Gaps, g => g.Reason == EnergyGapReason.MonitoringPaused);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    public async Task MonitoringHostedService_PauseThenShutdownServiceWithoutResume_RecordsGapCheckpointsWalWritesMarkerAndStopsHost()
    {
        var harness = await StartHostedServiceHarnessAsync(
            "pause_shutdown",
            SamplingPolicy.Ms500,
            () => [CreateCpuSample(55.0), CreateGpuSample(25.0)]);

        try
        {
            await using var client = new NamedPipeIpcClient(harness.PipeName, connectTimeoutMs: 5000);
            await WaitForServiceReadyAsync(client, harness.Cts.Token);

            Assert.True(await client.PauseMonitoringAsync(harness.Cts.Token));
            await Task.Delay(250, harness.Cts.Token);

            bool shutdownOk = await client.ShutdownServiceAsync(harness.Cts.Token);
            Assert.True(shutdownOk);

            // ShutdownService triggers IHostApplicationLifetime.StopApplication() asynchronously after returning true
            await harness.Lifetime.WaitForStopAsync(TimeSpan.FromSeconds(5));

            Assert.True(File.Exists(harness.Options.CleanShutdownMarkerPath), "Expected clean_shutdown.marker after ShutdownService.");

            await harness.HostedService.StopAsync(CancellationToken.None);
            SqliteConnection.ClearAllPools();

            var walPath = harness.Options.DatabasePath + "-wal";
            if (File.Exists(walPath))
            {
                Assert.Equal(0L, new FileInfo(walPath).Length);
            }

            await using var verifyDb = new SqliteTelemetryDatabase(harness.Options.DatabasePath, harness.Options.BackupsDirectory);
            var timeline = await verifyDb.GetTimelineAsync(
                new TimelineQuery(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5), TimelineResolution.Raw));
            var gap = Assert.Single(timeline.Gaps, g => g.Reason == EnergyGapReason.MonitoringPaused);
            Assert.False(gap.UnmeasuredEstimateFlag);
            Assert.True(gap.EndUtc >= gap.StartUtc);
            Assert.NotEmpty(timeline.Buckets);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    public void SystemLifecycleMonitor_StartsAndDisposesWithoutWpf_AndServiceAndNotificationsHaveNoWpfReferences()
    {
        // Exercise Win32 message-window Start/Dispose lifecycle on a non-WPF thread without Dispatcher/HwndSource
        using (var monitor = new SystemLifecycleMonitor())
        {
            monitor.Start();
            Thread.Sleep(50);
            monitor.Dispose();
            monitor.Dispose(); // idempotent
        }

        string[] forbiddenWpfAssemblies =
        [
            "PresentationFramework",
            "PresentationCore",
            "WindowsBase",
            "H.NotifyIcon.Wpf"
        ];

        var serviceAsm = typeof(MonitoringHostedService).Assembly;
        var notificationsAsm = typeof(NotificationService).Assembly;

        foreach (var asm in new[] { serviceAsm, notificationsAsm })
        {
            var referenced = asm.GetReferencedAssemblies().Select(a => a.Name).ToList();
            foreach (var forbidden in forbiddenWpfAssemblies)
            {
                Assert.DoesNotContain(referenced, r => string.Equals(r, forbidden, StringComparison.OrdinalIgnoreCase));
            }
        }

        var serviceDepsPath = Path.Combine(Path.GetDirectoryName(serviceAsm.Location)!, "WattScope.BackgroundService.deps.json");
        Assert.True(File.Exists(serviceDepsPath), $"Expected deps.json at '{serviceDepsPath}'.");
        var depsContent = File.ReadAllText(serviceDepsPath);
        Assert.DoesNotContain("PresentationFramework", depsContent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PresentationCore", depsContent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("WindowsBase", depsContent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("H.NotifyIcon", depsContent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NamedPipeIpcServer_ConcurrentWorkers_ServeFastRequestsUnder50MsWhileAnotherHandlerIsBlocked()
    {
        Assert.Equal(4, PipeConstants.MaxServerInstances);

        var pipeName = "WattScope.ConcurrentPipeTest." + Guid.NewGuid().ToString("N");
        int blockedCount = 0;
        var allThreeSlowEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

        await using var server = new NamedPipeIpcServer(pipeName);
        await server.StartAsync(async (req, ct) =>
        {
            if (req.Command == "SlowBlocked")
            {
                if (Interlocked.Increment(ref blockedCount) == 3)
                {
                    allThreeSlowEntered.TrySetResult();
                }
                await releaseSlow.Task.WaitAsync(ct);
                return new IpcResponse(true, null, "\"slow-done\"", req.CorrelationId);
            }

            var status = new ServiceStatusDto("UserMode", false, "test.db", 12.3, 1000, DateTimeOffset.UtcNow, 4096, ["Sim"]);
            return new IpcResponse(true, null, JsonSerializer.Serialize(status, jsonOpts), req.CorrelationId);
        });

        await using var slowClient1 = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 5000);
        await using var slowClient2 = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 5000);
        await using var slowClient3 = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 5000);
        await using var fastClient1 = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 5000);
        await using var fastClient2 = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 5000);

        // Warm up fast client so JIT/type initialization doesn't skew pipe RTT measurement
        var warmup = await fastClient1.GetServiceStatusAsync();
        Assert.NotNull(warmup);

        // Occupy 3 of the 4 concurrent server workers simultaneously
        var slowTasks = new[]
        {
            slowClient1.SendAsync(new IpcRequest("SlowBlocked")),
            slowClient2.SendAsync(new IpcRequest("SlowBlocked")),
            slowClient3.SendAsync(new IpcRequest("SlowBlocked"))
        };
        await allThreeSlowEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            // While workers 1..3 are blocked, the 4th worker must serve fast requests in < 50ms with zero ACL errors
            var sw1 = Stopwatch.StartNew();
            var s1 = await fastClient1.GetServiceStatusAsync();
            sw1.Stop();

            var sw2 = Stopwatch.StartNew();
            var s2 = await fastClient2.GetServiceStatusAsync();
            sw2.Stop();

            Assert.NotNull(s1);
            Assert.NotNull(s2);
            Assert.Equal(0, server.WorkerAclErrorCount);
            Assert.True(sw1.Elapsed.TotalMilliseconds < 50.0, $"Expected fast IPC #1 < 50ms while 3 slow handlers blocked, took {sw1.Elapsed.TotalMilliseconds:F2} ms");
            Assert.True(sw2.Elapsed.TotalMilliseconds < 50.0, $"Expected fast IPC #2 < 50ms while 3 slow handlers blocked, took {sw2.Elapsed.TotalMilliseconds:F2} ms");
        }
        finally
        {
            releaseSlow.TrySetResult();
        }

        var slowResponses = await Task.WhenAll(slowTasks).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(slowResponses, r => Assert.True(r.Success));
        Assert.Equal(0, server.WorkerAclErrorCount);
    }

    [Fact]
    public async Task MonitoringHostedService_LockFreeVolatileReads_DoNotBlockDuringSlowPollOrTopologyRefresh()
    {
        var dataDir = Path.Combine(_tempDir, "lockfree_volatile");
        Directory.CreateDirectory(dataDir);
        var pipeName = "WattScope.LockFreePipe." + Guid.NewGuid().ToString("N");
        var options = HostRuntimeOptions.Parse(["--user-mode", "--data-dir", dataDir], isWindowsServiceOverride: false);

        await using var db = new SqliteTelemetryDatabase(options.DatabasePath, options.BackupsDirectory);
        await db.InitializeAsync();
        await db.SaveSettingsAsync(new AppSettings { SamplingPolicy = SamplingPolicy.Ms500 });

        var slowPollEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlowPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowTopoEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlowTopo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        int pollPhase = 0;
        var provider = new ControllableHardwareProvider(
            async ct =>
            {
                int call = Interlocked.Increment(ref pollPhase);
                if (call == 2)
                {
                    slowPollEntered.TrySetResult();
                    await releaseSlowPoll.Task.WaitAsync(ct);
                }

                // On call >= 2 introduce a new device id so TopologyTracker triggers off-lock HandleTopologyChangeAsync
                var list = new List<TelemetrySample> { CreateCpuSample(50.0) };
                if (call >= 2)
                {
                    list.Add(CreateGpuSample(25.0));
                }
                return list;
            },
            async ct =>
            {
                slowTopoEntered.TrySetResult();
                await releaseSlowTopo.Task.WaitAsync(ct);
            });

        using var tariffUpdater = new EvnTariffUpdater(new TariffUpdaterOptions
        {
            OfficialUrls = Array.Empty<string>(),
            CacheFilePath = options.TariffCachePath
        });
        var secretStore = new StubSecretStore();
        var billing = new VietnamBillingEngine();
        var appProfiler = new AppEnergyProfiler(new FakeProcessMetricsSource(Array.Empty<ProcessActivityMetric>()));
        var analytics = new AnalyticsQueryService(db, billing);
        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        using var lifecycle = new SystemLifecycleMonitor();

        using var hostedService = new MonitoringHostedService(
            options,
            provider,
            new TelemetryNormalizer(),
            new TopologyAndFaultTracker(),
            new PowerBreakdownEstimator(),
            billing,
            tariffUpdater,
            new CalibrationService(new CalibrationServiceOptions { PersistenceFilePath = options.CalibrationFilePath }),
            db,
            new SmartMeterClientFactory(secretStore),
            secretStore,
            appProfiler,
            new PowerStateDetector(),
            analytics,
            new NotificationService(),
            ipcServer,
            lifecycle);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await hostedService.StartAsync(cts.Token);

        try
        {
            await using var client = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 5000);
            await WaitForServiceReadyAsync(client, cts.Token);

            // Warm up client
            Assert.NotNull(await client.GetLiveSnapshotAsync(cts.Token));

            // Wait until poll #2 is actively holding _pipelineLock
            await slowPollEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Lock-free IPC handlers must still respond in < 50ms while _pipelineLock is held by PollAsync
            var sw = Stopwatch.StartNew();
            var snapDuringSlowPoll = await client.GetLiveSnapshotAsync(cts.Token);
            var capsDuringSlowPoll = await client.GetCapabilityMatrixAsync(cts.Token);
            var statusDuringSlowPoll = await client.GetServiceStatusAsync(cts.Token);
            sw.Stop();

            Assert.NotNull(snapDuringSlowPoll);
            Assert.NotEmpty(capsDuringSlowPoll);
            Assert.NotNull(statusDuringSlowPoll);
            Assert.True(sw.Elapsed.TotalMilliseconds < 50.0, $"Expected 3 lock-free reads < 50ms during slow poll, took {sw.Elapsed.TotalMilliseconds:F2} ms");

            // Release slow poll -> TopologyTracker detects gpu0 and runs HandleTopologyChangeAsync off-lock
            releaseSlowPoll.TrySetResult();
            await slowTopoEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // While HandleTopologyChangeAsync is blocked off-lock, IPC reads & sampling remain completely unblocked
            var swTopo = Stopwatch.StartNew();
            var snapDuringSlowTopo = await client.GetLiveSnapshotAsync(cts.Token);
            var statusDuringSlowTopo = await client.GetServiceStatusAsync(cts.Token);
            swTopo.Stop();

            Assert.NotNull(snapDuringSlowTopo);
            Assert.NotNull(statusDuringSlowTopo);
            Assert.True(swTopo.Elapsed.TotalMilliseconds < 50.0, $"Expected lock-free reads < 50ms during slow topology refresh, took {swTopo.Elapsed.TotalMilliseconds:F2} ms");

            releaseSlowTopo.TrySetResult();
        }
        finally
        {
            releaseSlowPoll.TrySetResult();
            releaseSlowTopo.TrySetResult();
            await hostedService.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task MonitoringHostedService_LiveSnapshot_PopulatesSystemBackgroundUnallocatedCoverageAnd450WDefaultWarning()
    {
        var dataDir = Path.Combine(_tempDir, "snapshot_metrics");
        Directory.CreateDirectory(dataDir);
        var pipeName = "WattScope.SnapshotFieldsPipe." + Guid.NewGuid().ToString("N");
        var options = HostRuntimeOptions.Parse(["--user-mode", "--data-dir", dataDir], isWindowsServiceOverride: false);

        await using var db = new SqliteTelemetryDatabase(options.DatabasePath, options.BackupsDirectory);
        await db.InitializeAsync();
        await db.SaveSettingsAsync(new AppSettings
        {
            Language = "en-US",
            SamplingPolicy = SamplingPolicy.Ms500
        });

        var simProvider = new SimulatedSensorProvider(
            "SimHardware",
            priority: 100,
            () => [CreateCpuSample(60.0), CreateGpuSample(40.0)]);

        var processSource = new FakeProcessMetricsSource(
        [
            new ProcessActivityMetric(1001, "chrome", IsSystemProcess: false, CpuPercent: 30.0, GpuPercent: 10.0, DiskBytesPerSec: 1024.0, MemoryMb: 512.0),
            new ProcessActivityMetric(4, "System", IsSystemProcess: true, CpuPercent: 20.0, GpuPercent: 5.0, DiskBytesPerSec: 512.0, MemoryMb: 256.0)
        ]);

        using var tariffUpdater = new EvnTariffUpdater(new TariffUpdaterOptions
        {
            OfficialUrls = Array.Empty<string>(),
            CacheFilePath = options.TariffCachePath
        });
        var secretStore = new StubSecretStore();
        var billing = new VietnamBillingEngine();
        var appProfiler = new AppEnergyProfiler(processSource);
        var analytics = new AnalyticsQueryService(db, billing);
        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        using var lifecycle = new SystemLifecycleMonitor();

        using var hostedService = new MonitoringHostedService(
            options,
            simProvider,
            new TelemetryNormalizer(),
            new TopologyAndFaultTracker(),
            new PowerBreakdownEstimator(),
            billing,
            tariffUpdater,
            new CalibrationService(new CalibrationServiceOptions { PersistenceFilePath = options.CalibrationFilePath }),
            db,
            new SmartMeterClientFactory(secretStore),
            secretStore,
            appProfiler,
            new PowerStateDetector(),
            analytics,
            new NotificationService(),
            ipcServer,
            lifecycle);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await hostedService.StartAsync(cts.Token);

        try
        {
            await using var client = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 5000);
            await WaitForServiceReadyAsync(client, cts.Token);

            LiveSnapshotDto? snapshot = null;
            await WaitUntilAsync(async () =>
            {
                var candidate = await client.GetLiveSnapshotAsync(cts.Token);
                if (candidate is not null && candidate.TopApps.Count > 0 && candidate.ValidTelemetryHours > 0.0)
                {
                    snapshot = candidate;
                    return true;
                }
                return false;
            }, TimeSpan.FromSeconds(8), cts.Token);

            Assert.NotNull(snapshot);
            Assert.True(snapshot!.SystemBackgroundWatts > 0.0, $"Expected SystemBackgroundWatts > 0, got {snapshot.SystemBackgroundWatts}");
            Assert.True(snapshot.UnallocatedWatts >= 0.0, $"Expected UnallocatedWatts >= 0, got {snapshot.UnallocatedWatts}");

            double appsSum = snapshot.TopApps.Sum(a => a.AttributedWatts);
            double reconciledTotal = appsSum + snapshot.SystemBackgroundWatts + snapshot.UnallocatedWatts;
            Assert.InRange(Math.Abs(reconciledTotal - snapshot.Breakdown.PPcAcWatts), 0.0, 0.25);

            Assert.True(snapshot.ValidTelemetryHours > 0.0);
            Assert.True(snapshot.ValidTelemetryDays >= 1);
            Assert.NotNull(snapshot.FirstTelemetryDateInCycle);

            Assert.Contains(snapshot.Warnings, w => w.Contains("450W", StringComparison.OrdinalIgnoreCase) && w.Contains("72%", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(snapshot.Warnings, w => w.Contains("550W", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await hostedService.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task MonitoringHostedService_SamplingLoop_RemainsResilientWhenHardwareProviderThrows()
    {
        var dataDir = Path.Combine(_tempDir, "provider_fault_resilience");
        Directory.CreateDirectory(dataDir);
        var pipeName = "WattScope.FaultResiliencePipe." + Guid.NewGuid().ToString("N");
        var options = HostRuntimeOptions.Parse(["--user-mode", "--data-dir", dataDir], isWindowsServiceOverride: false);

        await using var db = new SqliteTelemetryDatabase(options.DatabasePath, options.BackupsDirectory);
        await db.InitializeAsync();
        await db.SaveSettingsAsync(new AppSettings { SamplingPolicy = SamplingPolicy.Ms500 });

        int pollCalls = 0;
        var provider = new ControllableHardwareProvider(
            _ =>
            {
                int n = Interlocked.Increment(ref pollCalls);
                if (n is 2 or 3)
                {
                    throw new InvalidOperationException($"Simulated transient hardware fault on poll #{n}");
                }

                return Task.FromResult<IReadOnlyList<TelemetrySample>>([CreateCpuSample(45.0), CreateGpuSample(20.0)]);
            });

        using var tariffUpdater = new EvnTariffUpdater(new TariffUpdaterOptions
        {
            OfficialUrls = Array.Empty<string>(),
            CacheFilePath = options.TariffCachePath
        });
        var secretStore = new StubSecretStore();
        var billing = new VietnamBillingEngine();
        var appProfiler = new AppEnergyProfiler(new FakeProcessMetricsSource(Array.Empty<ProcessActivityMetric>()));
        var analytics = new AnalyticsQueryService(db, billing);
        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        using var lifecycle = new SystemLifecycleMonitor();

        using var hostedService = new MonitoringHostedService(
            options,
            provider,
            new TelemetryNormalizer(),
            new TopologyAndFaultTracker(),
            new PowerBreakdownEstimator(),
            billing,
            tariffUpdater,
            new CalibrationService(new CalibrationServiceOptions { PersistenceFilePath = options.CalibrationFilePath }),
            db,
            new SmartMeterClientFactory(secretStore),
            secretStore,
            appProfiler,
            new PowerStateDetector(),
            analytics,
            new NotificationService(),
            ipcServer,
            lifecycle);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await hostedService.StartAsync(cts.Token);

        try
        {
            await using var client = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 5000);
            await WaitForServiceReadyAsync(client, cts.Token);

            // Wait past the two throwing polls (#2 and #3) and verify recovery on poll #4+
            await WaitUntilAsync(() => Volatile.Read(ref pollCalls) >= 5, TimeSpan.FromSeconds(8), cts.Token);

            var status = await client.GetServiceStatusAsync(cts.Token);
            Assert.NotNull(status);
            var snap = await client.GetLiveSnapshotAsync(cts.Token);
            Assert.NotNull(snap);
            Assert.True(snap!.Breakdown.PDcWatts >= 60.0, $"Expected healthy recovered PDcWatts >= 60W, got {snap.Breakdown.PDcWatts}");
        }
        finally
        {
            await hostedService.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task NotificationService_FormatsCleanLocalizedMessagesForViAndEn()
    {
        var sink = new RecordingAlertSink();
        var svc = new NotificationService([sink], () => new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero), language: "vi-VN");
        var policy = new AlertPolicy { MonthlyBudgetVnd = 100_000m, MonthlyBudgetKwh = 50.0, CooldownMinutes = 0 };
        var billing = new BillingResult
        {
            CycleStartDate = new DateOnly(2026, 12, 1),
            CycleEndDate = new DateOnly(2026, 12, 31),
            TotalPcEnergyKwh = 45m,
            TotalCostIncVatVnd = 90_000m
        };
        var breakdown = new PowerBreakdown { TimestampUtc = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero), PTotalWatts = 120.0, OverallConfidence = ConfidenceInfo.High() };

        var viAlerts = await svc.EvaluateAlertsAsync(breakdown, billing, Array.Empty<SensorCapabilityEntry>(), policy);
        var viAlert = Assert.Single(viAlerts);
        Assert.DoesNotContain("/", viAlert.Title);
        Assert.Contains("đ", viAlert.Message);
        Assert.DoesNotContain("VNĐ", viAlert.Message);

        svc.SetLanguage("en-US");
        var enAlerts = await svc.EvaluateAlertsAsync(breakdown, billing, Array.Empty<SensorCapabilityEntry>(), policy);
        var enAlert = Assert.Single(enAlerts);
        Assert.DoesNotContain("/", enAlert.Title);
        Assert.Contains("Budget", enAlert.Title);
    }

    private sealed class ControllableHardwareProvider : IHardwareSensorProvider
    {
        private readonly Func<CancellationToken, Task<IReadOnlyList<TelemetrySample>>> _pollAsync;
        private readonly Func<CancellationToken, Task>? _onTopologyChangeAsync;

        public ControllableHardwareProvider(
            Func<CancellationToken, Task<IReadOnlyList<TelemetrySample>>> pollAsync,
            Func<CancellationToken, Task>? onTopologyChangeAsync = null)
        {
            _pollAsync = pollAsync;
            _onTopologyChangeAsync = onTopologyChangeAsync;
        }

        public string Name => "ControllableHardware";
        public int Priority => 100;

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task<IReadOnlyList<SensorCapabilityEntry>> DiscoverCapabilitiesAsync(CancellationToken cancellationToken = default)
        {
            var samples = await _pollAsync(cancellationToken).ConfigureAwait(false);
            return samples.Select(s => new SensorCapabilityEntry(
                s.Provider,
                s.DeviceId,
                s.SensorName,
                s.Category,
                s.MeasurementScope,
                SensorAvailability.Available,
                "Controllable test sensor")).ToList();
        }

        public Task<IReadOnlyList<TelemetrySample>> PollAsync(CancellationToken cancellationToken = default) =>
            _pollAsync(cancellationToken);

        public Task HandleTopologyChangeAsync(CancellationToken cancellationToken = default) =>
            _onTopologyChangeAsync is not null ? _onTopologyChangeAsync(cancellationToken) : Task.CompletedTask;
    }

    private static TelemetrySample CreateCpuSample(double watts) => new()
    {
        DeviceId = "cpu0",
        ComponentId = "cpu0",
        SensorId = "cpu:pkg",
        SensorName = "Simulated CPU Package",
        Provider = "SimHardware",
        Category = ComponentCategory.CpuPackage,
        TimestampUtc = DateTimeOffset.UtcNow,
        MonotonicTicks = System.Diagnostics.Stopwatch.GetTimestamp(),
        PowerWatts = watts,
        MeasurementScope = MeasurementScope.CpuPackage,
        MeasurementType = MeasurementType.HardwareReported,
        Confidence = ConfidenceInfo.High(),
        SampleAge = TimeSpan.Zero,
        Status = SensorStatus.Ok
    };

    private static TelemetrySample CreateGpuSample(double watts) => new()
    {
        DeviceId = "gpu0",
        ComponentId = "gpu0",
        SensorId = "gpu:board",
        SensorName = "Simulated GPU Board",
        Provider = "SimHardware",
        Category = ComponentCategory.GpuBoard,
        TimestampUtc = DateTimeOffset.UtcNow,
        MonotonicTicks = System.Diagnostics.Stopwatch.GetTimestamp(),
        PowerWatts = watts,
        MeasurementScope = MeasurementScope.GpuBoard,
        MeasurementType = MeasurementType.Estimated,
        Confidence = ConfidenceInfo.Medium(),
        SampleAge = TimeSpan.Zero,
        Status = SensorStatus.Ok
    };

    private static async Task<ServiceStatusDto> WaitForServiceReadyAsync(NamedPipeIpcClient client, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 30; attempt++)
        {
            try
            {
                var status = await client.GetServiceStatusAsync(ct);
                if (status is not null)
                {
                    return status;
                }
            }
            catch
            {
                await Task.Delay(75, ct);
            }
        }

        throw new TimeoutException("MonitoringHostedService IPC server did not become ready in time.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException($"Condition not met within {timeout}.");
            }
            await Task.Delay(35, ct);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException($"Async condition not met within {timeout}.");
            }
            await Task.Delay(35, ct);
        }
    }

    private async Task<HostedServiceHarness> StartHostedServiceHarnessAsync(
        string folderName,
        SamplingPolicy samplingPolicy,
        Func<IReadOnlyList<TelemetrySample>> sampleFactory)
    {
        var dataDir = Path.Combine(_tempDir, folderName);
        Directory.CreateDirectory(dataDir);
        var pipeName = "WattScope.TestPipe." + Guid.NewGuid().ToString("N");
        var options = HostRuntimeOptions.Parse(["--user-mode", "--data-dir", dataDir], isWindowsServiceOverride: false);

        var db = new SqliteTelemetryDatabase(options.DatabasePath, options.BackupsDirectory);
        await db.InitializeAsync();
        await db.SaveSettingsAsync(new AppSettings { SamplingPolicy = samplingPolicy });

        var simProvider = new SimulatedSensorProvider("SimHardware", priority: 100, sampleFactory);
        var tariffUpdater = new EvnTariffUpdater(new TariffUpdaterOptions
        {
            OfficialUrls = Array.Empty<string>(),
            CacheFilePath = options.TariffCachePath
        });
        var secretStore = new StubSecretStore();
        var billing = new VietnamBillingEngine();
        var appProfiler = new AppEnergyProfiler(new FakeProcessMetricsSource(Array.Empty<ProcessActivityMetric>()));
        var analytics = new AnalyticsQueryService(db, billing);
        var ipcServer = new NamedPipeIpcServer(pipeName);
        var lifecycle = new SystemLifecycleMonitor();
        var lifetime = new TestHostApplicationLifetime();

        var hostedService = new MonitoringHostedService(
            options,
            simProvider,
            new TelemetryNormalizer(),
            new TopologyAndFaultTracker(),
            new PowerBreakdownEstimator(),
            billing,
            tariffUpdater,
            new CalibrationService(new CalibrationServiceOptions { PersistenceFilePath = options.CalibrationFilePath }),
            db,
            new SmartMeterClientFactory(secretStore),
            secretStore,
            appProfiler,
            new PowerStateDetector(),
            analytics,
            new NotificationService(),
            ipcServer,
            lifecycle,
            lifetime);

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await hostedService.StartAsync(cts.Token);

        return new HostedServiceHarness(options, pipeName, db, tariffUpdater, ipcServer, lifecycle, lifetime, hostedService, cts);
    }

    private sealed class TestHostApplicationLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _startedCts = new();
        private readonly CancellationTokenSource _stoppingCts = new();
        private readonly CancellationTokenSource _stoppedCts = new();
        private readonly TaskCompletionSource _stopCalledTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken ApplicationStarted => _startedCts.Token;
        public CancellationToken ApplicationStopping => _stoppingCts.Token;
        public CancellationToken ApplicationStopped => _stoppedCts.Token;

        public void StopApplication()
        {
            if (!_stoppingCts.IsCancellationRequested)
            {
                _stoppingCts.Cancel();
            }
            _stopCalledTcs.TrySetResult();
        }

        public async Task WaitForStopAsync(TimeSpan timeout)
        {
            await _stopCalledTcs.Task.WaitAsync(timeout);
        }

        public void Dispose()
        {
            _startedCts.Dispose();
            _stoppingCts.Dispose();
            _stoppedCts.Dispose();
        }
    }

    private sealed class HostedServiceHarness : IAsyncDisposable
    {
        private readonly NamedPipeIpcServer _ipcServer;
        private readonly SystemLifecycleMonitor _lifecycle;
        private readonly EvnTariffUpdater _tariffUpdater;

        public HostedServiceHarness(
            HostRuntimeOptions options,
            string pipeName,
            SqliteTelemetryDatabase database,
            EvnTariffUpdater tariffUpdater,
            NamedPipeIpcServer ipcServer,
            SystemLifecycleMonitor lifecycle,
            TestHostApplicationLifetime lifetime,
            MonitoringHostedService hostedService,
            CancellationTokenSource cts)
        {
            Options = options;
            PipeName = pipeName;
            Database = database;
            _tariffUpdater = tariffUpdater;
            _ipcServer = ipcServer;
            _lifecycle = lifecycle;
            Lifetime = lifetime;
            HostedService = hostedService;
            Cts = cts;
        }

        public HostRuntimeOptions Options { get; }
        public string PipeName { get; }
        public SqliteTelemetryDatabase Database { get; }
        public TestHostApplicationLifetime Lifetime { get; }
        public MonitoringHostedService HostedService { get; }
        public CancellationTokenSource Cts { get; }

        public async ValueTask DisposeAsync()
        {
            try { await HostedService.StopAsync(CancellationToken.None); } catch { }
            HostedService.Dispose();
            await _ipcServer.DisposeAsync();
            _lifecycle.Dispose();
            _tariffUpdater.Dispose();
            await Database.DisposeAsync();
            Lifetime.Dispose();
            Cts.Dispose();
        }
    }

    private sealed class StaticJsonHttpHandler : HttpMessageHandler
    {
        private readonly string _json;

        public StaticJsonHttpHandler(string json)
        {
            _json = json;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_json, Encoding.UTF8, "application/json")
            });
        }
    }
}
