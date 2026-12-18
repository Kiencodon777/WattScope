using System.Collections;
using System.Globalization;
using System.IO;
using System.Resources;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Baml2006;
using System.Windows.Markup;
using Microsoft.Data.Sqlite;
using WattScope.Analytics;
using WattScope.BackgroundService;
using WattScope.BillingEngine;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Models;
using WattScope.Database;
using WattScope.Notifications;
using WattScope.TariffUpdater;
using WattScope.UI.Converters;
using WattScope.UI.Services;
using WattScope.UI.ViewModels;
using Xunit;

namespace WattScope.Tests;

public sealed class UiAndEndToEndTests : IDisposable
{
    private readonly string _tempDir;

    public UiAndEndToEndTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "WattScopeUiTests_" + Guid.NewGuid().ToString("N"));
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

    private static Task RunOnStaAsync(Func<Task> action)
    {
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                dispatcher.BeginInvoke(async () =>
                {
                    try
                    {
                        await action();
                        tcs.SetResult(null);
                    }
                    catch (Exception ex)
                    {
                        tcs.SetException(ex);
                    }
                    finally
                    {
                        dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background);
                    }
                });
                System.Windows.Threading.Dispatcher.Run();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    private static ResourceDictionary LoadCompiledBamlDictionary(string bamlKey)
    {
        var asm = typeof(LocalizationService).Assembly;
        using var resStream = asm.GetManifestResourceStream("WattScope.g.resources")
            ?? throw new InvalidOperationException("WattScope.g.resources manifest stream not found.");
        using var reader = new ResourceReader(resStream);
        foreach (DictionaryEntry entry in reader)
        {
            if (entry.Key is string key &&
                string.Equals(key, bamlKey, StringComparison.OrdinalIgnoreCase) &&
                entry.Value is Stream bamlStream)
            {
                using var bamlReader = new Baml2006Reader(bamlStream);
                return (ResourceDictionary)XamlReader.Load(bamlReader);
            }
        }

        throw new KeyNotFoundException($"Compiled BAML resource '{bamlKey}' not found in WattScope.g.resources.");
    }

    [Fact]
    public async Task UiIpcPipeClient_RoundtripsLengthPrefixedJsonWithLiveServer()
    {
        var pipeName = "WattScope.UiIpcTest." + Guid.NewGuid().ToString("N");
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

        var sampleSnapshot = new LiveSnapshotDto
        {
            Breakdown = new PowerBreakdown
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                PDcWatts = 110.0,
                PPcAcWatts = 130.0,
                PPsuLossWatts = 20.0,
                PMonitorsWatts = 25.0,
                PTotalWatts = 155.0,
                PsuEfficiency = 0.846,
                PsuLoadFraction = 0.20,
                OperatingMode = OperatingMode.SoftwareEstimation,
                OverallMeasurementType = MeasurementType.Estimated,
                OverallConfidence = ConfidenceInfo.Medium()
            },
            TodayEnergyKwh = 1.25,
            TodayCostVnd = 2500m,
            MonthEnergyKwh = 34.5,
            MonthCostVnd = 70000m,
            ActivePowerState = PowerStateKind.BrowsingOrOffice,
            ActiveTariff = EvnReferenceSeeds.CreateDecision2892ReferenceSeed(),
            SamplingPolicy = SamplingPolicy.Sec1,
            CollectorMode = "UserMode",
            Capabilities =
            [
                new SensorCapabilityEntry("WindowsEnergyMeter", "cpu0", "CPU Package", ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, SensorAvailability.Available, "OK")
            ]
        };

        var billing = new VietnamBillingEngine().CalculateCost(new BillingInput
        {
            CycleStartDate = new DateOnly(2026, 11, 1),
            CycleEndDate = new DateOnly(2026, 11, 30),
            TotalPcEnergyKwh = 34.5m,
            CalculationMode = BillingCalculationMode.EvnProgressive,
            Schedule = EvnReferenceSeeds.CreateDecision2892ReferenceSeed(),
            IncludeVat = true
        });

        await using var server = new NamedPipeIpcServer(pipeName);
        await server.StartAsync((req, _) =>
        {
            IpcResponse resp = req.Command switch
            {
                IpcCommands.GetLiveSnapshot => new IpcResponse(true, null, JsonSerializer.Serialize(sampleSnapshot, jsonOpts), req.CorrelationId),
                IpcCommands.GetCapabilityMatrix => new IpcResponse(true, null, JsonSerializer.Serialize(sampleSnapshot.Capabilities, jsonOpts), req.CorrelationId),
                IpcCommands.GetServiceStatus => new IpcResponse(true, null, JsonSerializer.Serialize(new ServiceStatusDto("UserMode", false, "mem.db", 12.3, 1000, DateTimeOffset.UtcNow, 4096, ["WindowsEnergyMeter"]), jsonOpts), req.CorrelationId),
                IpcCommands.TriggerIntegrityCheck => new IpcResponse(true, null, JsonSerializer.Serialize(new DatabaseIntegrityReport(true, "ok", DateTimeOffset.UtcNow), jsonOpts), req.CorrelationId),
                "GetBillingSummary" => new IpcResponse(true, null, JsonSerializer.Serialize(billing, jsonOpts), req.CorrelationId),
                _ => new IpcResponse(false, "Unsupported", null, req.CorrelationId)
            };
            return Task.FromResult(resp);
        });

        await using var client = new IpcPipeClient(pipeName, connectTimeoutMs: 3000);
        var snap = await client.GetLiveSnapshotAsync();
        Assert.NotNull(snap);
        Assert.Equal(155.0, snap!.Breakdown.PTotalWatts, precision: 2);
        Assert.True(client.LastRoundtripMs >= 0.0);

        var caps = await client.GetCapabilityMatrixAsync();
        Assert.Single(caps);

        var status = await client.GetServiceStatusAsync();
        Assert.NotNull(status);
        Assert.Equal("UserMode", status!.Mode);

        var integrity = await client.TriggerIntegrityCheckAsync();
        Assert.NotNull(integrity);
        Assert.True(integrity!.Passed);

        var gotBilling = await client.GetBillingSummaryAsync();
        Assert.NotNull(gotBilling);
        Assert.Equal(billing.TotalCostIncVatVnd, gotBilling!.TotalCostIncVatVnd);
    }

    [Fact]
    public async Task UiLocalizationAndThemes_LoadAndSwitchDictionariesWithoutExceptions()
    {
        await RunOnStaAsync(() =>
        {
            // Verify compiled BAML ResourceDictionaries from WattScope.dll load cleanly
            var viDict = LoadCompiledBamlDictionary("resources/strings.vi-vn.baml");
            var enDict = LoadCompiledBamlDictionary("resources/strings.en-us.baml");
            var darkDict = LoadCompiledBamlDictionary("themes/dark.baml");
            var lightDict = LoadCompiledBamlDictionary("themes/light.baml");

            Assert.True(viDict.Contains("Nav.Dashboard"));
            Assert.True(enDict.Contains("Nav.Dashboard"));
            Assert.NotEqual(viDict["Tariff.ReferenceSeedBadge"], enDict["Tariff.ReferenceSeedBadge"]);
            Assert.True(darkDict.Count > 0);
            Assert.True(lightDict.Count > 0);

            var loc = new LocalizationService();
            int langChangedCount = 0;
            loc.LanguageChanged += (_, _) => langChangedCount++;

            loc.SetLanguage("vi-VN");
            Assert.True(loc.IsVietnamese);
            loc.SetLanguage("en-US");
            Assert.False(loc.IsVietnamese);
            Assert.Equal(2, langChangedCount);

            using var theme = new ThemeService();
            theme.Initialize(ThemePreference.Dark, reduceMotion: false, enableDwmBackdrop: false);
            Assert.True(theme.IsDarkActive);
            Assert.False(theme.EffectiveReduceMotion);

            theme.SetThemePreference(ThemePreference.Light);
            Assert.False(theme.IsDarkActive);

            theme.SetReduceMotion(true);
            Assert.True(theme.EffectiveReduceMotion);
            theme.SetReduceMotion(false);
            theme.SetFullscreenReduced(true);
            Assert.True(theme.EffectiveReduceMotion);

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task UiKeyViewModels_InstantiateAndExecuteCommandsOnStaThread()
    {
        var dbPath = Path.Combine(_tempDir, "ui_vm_test.db");
        var backupDir = Path.Combine(_tempDir, "backups");
        var pipeName = "WattScope.UiVmTest." + Guid.NewGuid().ToString("N");
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        await ipcServer.StartAsync(async (req, ct) =>
        {
            if (req.Command == IpcCommands.TriggerIntegrityCheck)
            {
                var report = await db.RunIntegrityCheckAsync(ct);
                return new IpcResponse(true, null, JsonSerializer.Serialize(report, jsonOpts), req.CorrelationId);
            }
            if (req.Command == IpcCommands.GetServiceStatus)
            {
                var status = new ServiceStatusDto("UserMode", false, dbPath, 1.0, 1000, DateTimeOffset.UtcNow, 4096, ["Sim"]);
                return new IpcResponse(true, null, JsonSerializer.Serialize(status, jsonOpts), req.CorrelationId);
            }
            if (req.Command == IpcCommands.GetCapabilityMatrix)
            {
                return new IpcResponse(true, null, "[]", req.CorrelationId);
            }
            return new IpcResponse(false, "Unsupported", null, req.CorrelationId);
        });

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            using var tariffUpdater = new EvnTariffUpdater(new TariffUpdaterOptions { OfficialUrls = Array.Empty<string>() });
            await using var ipc = new IpcPipeClient(pipeName, connectTimeoutMs: 2000);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, reduceMotion: false, enableDwmBackdrop: false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(
                ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);

            var dashVm = new DashboardViewModel(store, theme, loc);
            Assert.True(dashVm.ShowTariffUnverifiedBanner);
            Assert.True(dashVm.ShowPsuUncalibratedBanner);
            Assert.True(dashVm.IsDarkTheme);

            var billingVm = new BillingViewModel(store, analytics, billingEngine);
            await billingVm.OnActivatedAsync();
            Assert.Contains("Drift = 0", billingVm.ReconciliationNote);

            var diagVm = new DiagnosticsViewModel(store, ipc, db, analytics, new ReportExporter());
            await diagVm.OnActivatedAsync();
            await diagVm.RunIntegrityCheckCommand.ExecuteAsync(null);
            Assert.StartsWith("PASS", diagVm.IntegrityStatusText);

            var tariffVm = new TariffManagerViewModel(store, ipc, db, tariffUpdater, loc);
            await tariffVm.OnActivatedAsync();
            Assert.Equal(EvnReferenceSeeds.Decision2892VersionId, tariffVm.ActiveVersionId);
            Assert.Equal(5, tariffVm.ActiveTiers.Count);
            Assert.True(tariffVm.ShowOfflineFallbackBanner);
        });
    }

    [Fact]
    public async Task DiagnosticsViewModel_WhenIpcPipeOffline_FallsBackCleanlyToDirectDatabaseIntegrityCheck()
    {
        var dbPath = Path.Combine(_tempDir, "diag_offline.db");
        var backupDir = Path.Combine(_tempDir, "diag_backups");
        var deadPipe = "WattScope.NonExistentPipe." + Guid.NewGuid().ToString("N");

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            await using var ipc = new IpcPipeClient(deadPipe, connectTimeoutMs: 150);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(
                ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);

            var diagVm = new DiagnosticsViewModel(store, ipc, db, analytics, new ReportExporter());
            await diagVm.RunIntegrityCheckCommand.ExecuteAsync(null);
            Assert.StartsWith("PASS", diagVm.IntegrityStatusText);
        });
    }

    [Fact]
    public void UiConvertersAndTariffManagerViewXAML_BoolInvertAndCompiledBamlBindingsValid()
    {
        var converter = new BoolInvertConverter();
        Assert.Equal(false, converter.Convert(true, typeof(bool), string.Empty, CultureInfo.InvariantCulture));
        Assert.Equal(true, converter.Convert(false, typeof(bool), string.Empty, CultureInfo.InvariantCulture));
        Assert.Equal(false, converter.ConvertBack(true, typeof(bool), string.Empty, CultureInfo.InvariantCulture));
        Assert.Equal(true, converter.ConvertBack(false, typeof(bool), string.Empty, CultureInfo.InvariantCulture));

        // Verify App.baml defines BoolInvert & BoolVis keys used by TariffManagerView
        var appBaml = ReadCompiledBamlBytes("app.baml");
        Assert.True(BamlContainsIdentifier(appBaml, "BoolInvert"), "Expected 'BoolInvert' resource key in app.baml");
        Assert.True(BamlContainsIdentifier(appBaml, "BoolVis"), "Expected 'BoolVis' resource key in app.baml");
        Assert.True(BamlContainsIdentifier(appBaml, "BoolInvertConverter"), "Expected 'BoolInvertConverter' in app.baml");

        // Verify compiled TariffManagerView.baml contains expected resource references and ViewModel bindings
        var tariffBaml = ReadCompiledBamlBytes("views/tariffmanagerview.baml");
        foreach (var expected in new[]
        {
            "BoolInvert",
            "BoolVis",
            "ActiveVersionId",
            "ShowOfflineFallbackBanner",
            "VerificationBadgeText",
            "EffectiveFromText",
            "SourceUrl",
            "VatRateText",
            "ContentSha256",
            "LastCheckMessage",
            "ActiveTiers",
            "HistoricalTariffs",
            "ImportLocalManifestCommand",
            "CheckOfficialUpdatesCommand",
            "IsChecking"
        })
        {
            Assert.True(BamlContainsIdentifier(tariffBaml, expected), $"Expected '{expected}' in views/tariffmanagerview.baml");
        }
    }

    [Fact]
    public async Task InsightsViewModel_ResolvesAllAdvisorKeysInVietnameseAndEnglish()
    {
        var dbPath = Path.Combine(_tempDir, "insights_test.db");
        var backupDir = Path.Combine(_tempDir, "insights_backups");
        var pipeName = "WattScope.InsightsTest." + Guid.NewGuid().ToString("N");
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var idleBreakdown = new PowerBreakdown
        {
            TimestampUtc = now,
            PDcWatts = 68.0,
            PPcAcWatts = 80.0,
            PPsuLossWatts = 12.0,
            PMonitorsWatts = 55.0,
            PExternalWatts = 25.0,
            PTotalWatts = 160.0,
            PsuEfficiency = 0.85,
            PsuLoadFraction = 0.15,
            OperatingMode = OperatingMode.SoftwareEstimation,
            OverallMeasurementType = MeasurementType.Estimated,
            OverallConfidence = ConfidenceInfo.Medium()
        };

        // Seed 420 kWh monthly energy + top app > 500 Wh in DB so InsightsViewModel emits live + cycle insights
        await db.InsertSampleBatchAsync(
        [
            (
                idleBreakdown,
                new EnergyDeltaResult(420.0, 3600.0, IntegrationMethod.Trapezoidal),
                1_200_000m,
                EvnReferenceSeeds.Decision2892VersionId
            )
        ]);
        await db.InsertAppSamplesAsync(
        [
            new AppEnergySample(now, "heavyworker.exe", 4242, 40.0, 25.0, 0.0, 512.0, 55.0, 650.0)
        ]);

        var snap = new LiveSnapshotDto
        {
            Breakdown = idleBreakdown,
            TodayEnergyKwh = 5.0,
            TodayCostVnd = 12000m,
            MonthEnergyKwh = 420.0,
            MonthCostVnd = 1_200_000m,
            ActivePowerState = PowerStateKind.Idle,
            ActiveTariff = EvnReferenceSeeds.CreateDecision2892ReferenceSeed(),
            SamplingPolicy = SamplingPolicy.Sec1,
            CollectorMode = "UserMode"
        };

        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        await ipcServer.StartAsync((req, _) =>
        {
            if (req.Command == IpcCommands.GetLiveSnapshot)
            {
                return Task.FromResult(new IpcResponse(true, null, JsonSerializer.Serialize(snap, jsonOpts), req.CorrelationId));
            }
            if (req.Command == IpcCommands.GetServiceStatus)
            {
                var status = new ServiceStatusDto("UserMode", false, dbPath, 1.0, 1000, now, 4096, ["Sim"]);
                return Task.FromResult(new IpcResponse(true, null, JsonSerializer.Serialize(status, jsonOpts), req.CorrelationId));
            }
            return Task.FromResult(new IpcResponse(false, "Unsupported", null, req.CorrelationId));
        });

        var viDict = LoadCompiledBamlDictionary("resources/strings.vi-vn.baml");
        var enDict = LoadCompiledBamlDictionary("resources/strings.en-us.baml");

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            await using var ipc = new IpcPipeClient(pipeName, connectTimeoutMs: 3000);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(
                ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            await store.PollOnceAsync();

            var advisor = new SmartInsightsAdvisor();
            var insightsVm = new InsightsViewModel(store, analytics, advisor, loc);
            await insightsVm.OnActivatedAsync();

            Assert.True(insightsVm.Insights.Count >= 4);

            // Also run SmartInsightsAdvisor with always-on external standby so ALL 6 Insight.* keys are emitted
            var settingsWithExternal = new AppSettings
            {
                BaseHouseholdMonthlyKwh = 450m,
                PowerModel = new PowerModelConfig
                {
                    OperatingMode = OperatingMode.SoftwareEstimation,
                    Psu = new PsuConfig { IsUserConfigured = false },
                    ExternalDevices =
                    [
                        new ExternalDeviceConfig
                        {
                            DeviceId = "ext-router",
                            Name = "NAS + Router",
                            Watts = 25.0,
                            IsAlwaysOn = true,
                            Enabled = true
                        }
                    ]
                }
            };
            var monthReport = await analytics.GetBillingCycleReportAsync(settingsWithExternal);
            var allSix = advisor.Analyze(
                idleBreakdown,
                monthReport,
                settingsWithExternal,
                EvnReferenceSeeds.CreateDecision2892ReferenceSeed(),
                PowerStateKind.Idle);

            Assert.Equal(6, allSix.Count);

            foreach (var insight in allSix)
            {
                Assert.True(viDict.Contains(insight.TitleKey), $"Missing vi-VN key: {insight.TitleKey}");
                Assert.True(viDict.Contains(insight.DescriptionKey), $"Missing vi-VN key: {insight.DescriptionKey}");
                Assert.True(enDict.Contains(insight.TitleKey), $"Missing en-US key: {insight.TitleKey}");
                Assert.True(enDict.Contains(insight.DescriptionKey), $"Missing en-US key: {insight.DescriptionKey}");

                var viTitle = Assert.IsType<string>(viDict[insight.TitleKey]);
                var viDesc = Assert.IsType<string>(viDict[insight.DescriptionKey]);
                var enTitle = Assert.IsType<string>(enDict[insight.TitleKey]);
                var enDesc = Assert.IsType<string>(enDict[insight.DescriptionKey]);

                Assert.False(string.IsNullOrWhiteSpace(viTitle));
                Assert.False(string.IsNullOrWhiteSpace(viDesc));
                Assert.False(string.IsNullOrWhiteSpace(enTitle));
                Assert.False(string.IsNullOrWhiteSpace(enDesc));
                Assert.DoesNotContain("Insight.", viTitle, StringComparison.Ordinal);
                Assert.DoesNotContain("Insight.", enTitle, StringComparison.Ordinal);
            }

            // Switching language triggers clean refresh without exceptions
            loc.SetLanguage("en-US");
            loc.SetLanguage("vi-VN");
        });
    }

    [Fact]
    public async Task ApplicationsViewModel_LiveAndHistoricalRefresh_PreservesGpuAndConservation()
    {
        var dbPath = Path.Combine(_tempDir, "apps_vm_test.db");
        var backupDir = Path.Combine(_tempDir, "apps_vm_backups");
        var pipeName = "WattScope.AppsVmTest." + Guid.NewGuid().ToString("N");
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var breakdown = new PowerBreakdown
        {
            TimestampUtc = now,
            PDcWatts = 127.5,
            PPcAcWatts = 150.0,
            PPsuLossWatts = 22.5,
            PMonitorsWatts = 20.0,
            PExternalWatts = 10.0,
            PTotalWatts = 180.0,
            PsuEfficiency = 0.85,
            PsuLoadFraction = 0.25,
            OperatingMode = OperatingMode.SoftwareEstimation,
            OverallMeasurementType = MeasurementType.Estimated,
            OverallConfidence = ConfidenceInfo.Medium()
        };

        // Historical DB entries (200 W total => 170 W PC AC after 20 W monitor + 10 W external; 70 W app attributed)
        await db.InsertSampleBatchAsync(
        [
            (
                breakdown with { PTotalWatts = 200.0, PPcAcWatts = 170.0 },
                new EnergyDeltaResult(0.05, 1.0, IntegrationMethod.Trapezoidal),
                120m,
                EvnReferenceSeeds.Decision2892VersionId
            )
        ]);
        await db.InsertAppSamplesAsync(
        [
            new AppEnergySample(now.AddMinutes(-5), "renderstudio.exe", 9001, 45.0, 38.5, 2048.0, 1024.0, 70.0, 19.4)
        ]);

        var liveApps = new[]
        {
            new AppEnergySample(now, "gameclient.exe", 7777, 50.0, 62.5, 1024.0, 2048.0, 90.0, 25.0)
        };
        var snap = new LiveSnapshotDto
        {
            Breakdown = breakdown,
            TopApps = liveApps,
            TodayEnergyKwh = 1.0,
            MonthEnergyKwh = 10.0,
            ActivePowerState = PowerStateKind.GamingOr3D,
            ActiveTariff = EvnReferenceSeeds.CreateDecision2892ReferenceSeed(),
            SamplingPolicy = SamplingPolicy.Sec1,
            CollectorMode = "UserMode"
        };

        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        await ipcServer.StartAsync((req, _) =>
        {
            if (req.Command == IpcCommands.GetLiveSnapshot)
            {
                return Task.FromResult(new IpcResponse(true, null, JsonSerializer.Serialize(snap, jsonOpts), req.CorrelationId));
            }
            if (req.Command == IpcCommands.GetServiceStatus)
            {
                var status = new ServiceStatusDto("UserMode", false, dbPath, 1.0, 1000, now, 4096, ["Sim"]);
                return Task.FromResult(new IpcResponse(true, null, JsonSerializer.Serialize(status, jsonOpts), req.CorrelationId));
            }
            return Task.FromResult(new IpcResponse(false, "Unsupported", null, req.CorrelationId));
        });

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            await using var ipc = new IpcPipeClient(pipeName, connectTimeoutMs: 3000);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(
                ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            await store.PollOnceAsync();

            var appsVm = new ApplicationsViewModel(store, ipc, db);

            // 1) Live mode (SelectedWindowIndex = 0) preserves collector GPU% from IPC snapshot & power conservation
            appsVm.SelectedWindowIndex = 0;
            await appsVm.OnActivatedAsync();

            Assert.Single(appsVm.Apps);
            Assert.Equal("gameclient.exe", appsVm.Apps[0].ProcessName);
            Assert.Equal(62.5, appsVm.Apps[0].GpuPercent, precision: 2);
            Assert.Equal(150.0, appsVm.TotalPcAcWatts, precision: 2);
            Assert.Equal(90.0, appsVm.AppsSumWatts, precision: 2);
            Assert.Equal(
                appsVm.TotalPcAcWatts,
                appsVm.AppsSumWatts + appsVm.SystemBackgroundWatts + appsVm.UnallocatedWatts,
                precision: 1);

            // 2) Historical mode (SelectedWindowIndex = 1 => last 1h) conserves TotalPcAcWatts = Apps + SystemBackground + Unallocated
            appsVm.SelectedWindowIndex = 1;
            await appsVm.RefreshCommand.ExecuteAsync(null);

            Assert.NotEmpty(appsVm.Apps);
            Assert.Contains(appsVm.Apps, a => a.ProcessName == "renderstudio.exe" && Math.Abs(a.GpuPercent - 38.5) < 0.01);
            Assert.True(appsVm.TotalPcAcWatts > appsVm.AppsSumWatts);
            Assert.True(appsVm.SystemBackgroundWatts + appsVm.UnallocatedWatts > 0.0);
            Assert.Equal(
                appsVm.TotalPcAcWatts,
                appsVm.AppsSumWatts + appsVm.SystemBackgroundWatts + appsVm.UnallocatedWatts,
                precision: 1);
        });
    }

    [Fact]
    public async Task MiniMonitorViewModel_AndCompiledBaml_ExposeCpuGpuMonthAndAlwaysOnTopBindings()
    {
        var dbPath = Path.Combine(_tempDir, "mini_vm_test.db");
        var backupDir = Path.Combine(_tempDir, "mini_vm_backups");
        var pipeName = "WattScope.MiniVmTest." + Guid.NewGuid().ToString("N");
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var snap = new LiveSnapshotDto
        {
            Breakdown = new PowerBreakdown
            {
                TimestampUtc = now,
                PDcWatts = 100.0,
                PPcAcWatts = 118.0,
                PPsuLossWatts = 18.0,
                PMonitorsWatts = 22.0,
                PTotalWatts = 140.0,
                PsuEfficiency = 0.847,
                PsuLoadFraction = 0.22,
                OperatingMode = OperatingMode.SoftwareEstimation,
                OverallMeasurementType = MeasurementType.Estimated,
                OverallConfidence = ConfidenceInfo.Medium(),
                ComponentSamples =
                [
                    new TelemetrySample
                    {
                        DeviceId = "cpu0", ComponentId = "cpu0", SensorId = "cpu:pkg", SensorName = "CPU Package",
                        Provider = "Sim", Category = ComponentCategory.CpuPackage, PowerWatts = 32.4,
                        MeasurementScope = MeasurementScope.CpuPackage, MeasurementType = MeasurementType.HardwareReported,
                        Confidence = ConfidenceInfo.High(), Status = SensorStatus.Ok
                    },
                    new TelemetrySample
                    {
                        DeviceId = "gpu0", ComponentId = "gpu0", SensorId = "gpu:board", SensorName = "GPU Board",
                        Provider = "Sim", Category = ComponentCategory.GpuBoard, PowerWatts = 48.6,
                        MeasurementScope = MeasurementScope.GpuBoard, MeasurementType = MeasurementType.Estimated,
                        Confidence = ConfidenceInfo.Medium(), Status = SensorStatus.Ok
                    }
                ]
            },
            TodayEnergyKwh = 1.5,
            TodayCostVnd = 3200m,
            MonthEnergyKwh = 45.0,
            MonthCostVnd = 123456m,
            ActivePowerState = PowerStateKind.BrowsingOrOffice,
            ActiveTariff = EvnReferenceSeeds.CreateDecision2892ReferenceSeed(),
            SamplingPolicy = SamplingPolicy.Sec1,
            CollectorMode = "UserMode"
        };

        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        await ipcServer.StartAsync((req, _) =>
        {
            IpcResponse resp = req.Command switch
            {
                IpcCommands.GetLiveSnapshot => new IpcResponse(true, null, JsonSerializer.Serialize(snap, jsonOpts), req.CorrelationId),
                IpcCommands.GetServiceStatus => new IpcResponse(true, null, JsonSerializer.Serialize(new ServiceStatusDto("UserMode", false, dbPath, 120.0, 1000, now, 4096, ["Sim"]), jsonOpts), req.CorrelationId),
                _ => new IpcResponse(false, "Unsupported", null, req.CorrelationId)
            };
            return Task.FromResult(resp);
        });

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            await using var ipc = new IpcPipeClient(pipeName, connectTimeoutMs: 3000);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, reduceMotion: false, enableDwmBackdrop: false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(
                ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);

            var offlineMiniVm = new MiniMonitorViewModel(store, loc, theme);
            Assert.True(offlineMiniVm.IsAlwaysOnTop);
            Assert.Equal("CPU: — W", offlineMiniVm.CpuWattsText);
            Assert.Equal("GPU: — W", offlineMiniVm.GpuWattsText);
            Assert.False(string.IsNullOrWhiteSpace(offlineMiniVm.MonthCostText));

            offlineMiniVm.ToggleAlwaysOnTopCommand.Execute(null);
            Assert.False(offlineMiniVm.IsAlwaysOnTop);
            offlineMiniVm.ToggleAlwaysOnTopCommand.Execute(null);
            Assert.True(offlineMiniVm.IsAlwaysOnTop);

            await store.PollOnceAsync();

            var miniVm = new MiniMonitorViewModel(store, loc, theme);
            Assert.True(miniVm.IsAlwaysOnTop);
            Assert.Equal($"CPU: {32.4:F1} W", miniVm.CpuWattsText);
            Assert.Equal($"GPU: {48.6:F1} W", miniVm.GpuWattsText);
            Assert.Contains($"{123456m:N0} VNĐ", miniVm.MonthCostText);
            Assert.StartsWith("Tháng này:", miniVm.MonthCostText);

            loc.SetLanguage("en-US");
            Assert.StartsWith("Month:", miniVm.MonthCostText);
            Assert.Contains($"{123456m:N0} VNĐ", miniVm.MonthCostText);
        });

        var miniBaml = ReadCompiledBamlBytes("windows/minimonitorwindow.baml");
        foreach (var expected in new[] { "IsAlwaysOnTop", "CpuWattsText", "GpuWattsText", "MonthCostText" })
        {
            Assert.True(BamlContainsIdentifier(miniBaml, expected), $"Expected '{expected}' in windows/minimonitorwindow.baml");
        }
    }

    [Fact]
    public async Task DashboardViewModel_AndCompiledBaml_PopulateAllEightKpisAndConserveDcPower()
    {
        var dbPath = Path.Combine(_tempDir, "dash_kpi_test.db");
        var backupDir = Path.Combine(_tempDir, "dash_kpi_backups");
        var pipeName = "WattScope.DashKpiTest." + Guid.NewGuid().ToString("N");
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var seed = EvnReferenceSeeds.CreateDecision2892ReferenceSeed();
        var snap = new LiveSnapshotDto
        {
            Breakdown = new PowerBreakdown
            {
                TimestampUtc = now,
                PDcWatts = 120.0,
                PPcAcWatts = 141.2,
                PPsuLossWatts = 21.2,
                PMonitorsWatts = 24.0,
                PExternalWatts = 14.8,
                PTotalWatts = 180.0,
                PsuEfficiency = 0.85,
                PsuLoadFraction = 0.25,
                OperatingMode = OperatingMode.SoftwareEstimation,
                OverallMeasurementType = MeasurementType.Estimated,
                OverallConfidence = ConfidenceInfo.Medium(),
                ComponentSamples =
                [
                    new TelemetrySample
                    {
                        DeviceId = "cpu0", ComponentId = "cpu0", SensorId = "cpu:pkg", SensorName = "CPU Package",
                        Provider = "Sim", Category = ComponentCategory.CpuPackage, PowerWatts = 42.5,
                        MeasurementScope = MeasurementScope.CpuPackage, MeasurementType = MeasurementType.HardwareReported,
                        Confidence = ConfidenceInfo.High(), Status = SensorStatus.Ok
                    },
                    new TelemetrySample
                    {
                        DeviceId = "gpu0", ComponentId = "gpu0", SensorId = "gpu:board", SensorName = "GPU Board",
                        Provider = "Sim", Category = ComponentCategory.GpuBoard, PowerWatts = 63.5,
                        MeasurementScope = MeasurementScope.GpuBoard, MeasurementType = MeasurementType.HardwareReported,
                        Confidence = ConfidenceInfo.High(), Status = SensorStatus.Ok
                    },
                    new TelemetrySample
                    {
                        DeviceId = "ram0", ComponentId = "ram0", SensorId = "ram:dimm", SensorName = "RAM",
                        Provider = "Sim", Category = ComponentCategory.Ram, PowerWatts = 14.0,
                        MeasurementScope = MeasurementScope.Component, MeasurementType = MeasurementType.Estimated,
                        Confidence = ConfidenceInfo.Medium(), Status = SensorStatus.Ok
                    }
                ]
            },
            TodayEnergyKwh = 2.4,
            TodayCostVnd = 5200m,
            MonthEnergyKwh = 50.0,
            MonthCostVnd = 105000m,
            TodayAvgWatts = 145.2,
            TodayPeakWatts = 212.8,
            ActivePowerState = PowerStateKind.GamingOr3D,
            ActiveTariff = seed,
            SamplingPolicy = SamplingPolicy.Sec1,
            CollectorMode = "UserMode",
            ServiceStatus = new ServiceStatusDto("UserMode", false, dbPath, 3661.0, 1000, now, 8192, ["Sim"])
        };

        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        await ipcServer.StartAsync((req, _) =>
        {
            IpcResponse resp = req.Command switch
            {
                IpcCommands.GetLiveSnapshot => new IpcResponse(true, null, JsonSerializer.Serialize(snap, jsonOpts), req.CorrelationId),
                IpcCommands.GetServiceStatus => new IpcResponse(true, null, JsonSerializer.Serialize(snap.ServiceStatus, jsonOpts), req.CorrelationId),
                _ => new IpcResponse(false, "Unsupported", null, req.CorrelationId)
            };
            return Task.FromResult(resp);
        });

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            await using var ipc = new IpcPipeClient(pipeName, connectTimeoutMs: 3000);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, reduceMotion: false, enableDwmBackdrop: false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(
                ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);

            // Offline state still populates ActiveTariffTitleText / ActiveTariffVersionText and UptimeText ("—")
            var offlineDashVm = new DashboardViewModel(store, theme, loc);
            Assert.Equal(seed.DecisionTitle, offlineDashVm.ActiveTariffTitleText);
            Assert.Equal(seed.VersionId, offlineDashVm.ActiveTariffVersionText);
            Assert.Equal("—", offlineDashVm.UptimeText);

            await store.PollOnceAsync();

            var dashVm = new DashboardViewModel(store, theme, loc);
            Assert.EndsWith("VNĐ", dashVm.MonthEndForecastCostText);
            Assert.NotEqual("0 VNĐ", dashVm.MonthEndForecastCostText);
            Assert.Contains("kWh", dashVm.MonthEndForecastDetailText);
            Assert.Equal($"{42.5:F1} W", dashVm.CpuWattsText);
            Assert.Equal($"{63.5:F1} W", dashVm.GpuWattsText);
            Assert.Equal($"{14.0:F1} W", dashVm.OtherDcWattsText);
            Assert.Equal($"{212.8:F1} W", dashVm.PeakPowerText);
            Assert.Equal($"{145.2:F1} W", dashVm.AveragePowerText);
            Assert.Equal("01:01:01", dashVm.UptimeText);
            Assert.Equal(seed.DecisionTitle, dashVm.ActiveTariffTitleText);
            Assert.Equal(seed.VersionId, dashVm.ActiveTariffVersionText);

            double cpuW = double.Parse(dashVm.CpuWattsText[..^2], CultureInfo.CurrentCulture);
            double gpuW = double.Parse(dashVm.GpuWattsText[..^2], CultureInfo.CurrentCulture);
            double otherW = double.Parse(dashVm.OtherDcWattsText[..^2], CultureInfo.CurrentCulture);
            Assert.Equal(snap.Breakdown.PDcWatts, cpuW + gpuW + otherW, precision: 1);
        });

        var dashBaml = ReadCompiledBamlBytes("views/dashboardview.baml");
        foreach (var expected in new[]
        {
            "MonthEndForecastCostText",
            "MonthEndForecastDetailText",
            "CpuWattsText",
            "GpuWattsText",
            "OtherDcWattsText",
            "PeakPowerText",
            "AveragePowerText",
            "UptimeText",
            "ActiveTariffTitleText",
            "ActiveTariffVersionText"
        })
        {
            Assert.True(BamlContainsIdentifier(dashBaml, expected), $"Expected '{expected}' in views/dashboardview.baml");
        }
    }

    [Fact]
    public async Task IpcPipeClient_PauseResumeShutdown_AppStateStoreTrayTariff_AndLocalizationKeys()
    {
        var dbPath = Path.Combine(_tempDir, "tray_ipc_test.db");
        var backupDir = Path.Combine(_tempDir, "tray_ipc_backups");
        var pipeName = "WattScope.TrayIpcTest." + Guid.NewGuid().ToString("N");
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        var updatedTariff = EvnReferenceSeeds.CreateDecision2892ReferenceSeed() with
        {
            VersionId = "EVN-2892-VERIFIED-TEST",
            VerifiedFromOfficialWeb = true,
            SourceKind = TariffSourceKind.OfficialWebVerified,
            SourceUrl = EvnReferenceSeeds.OfficialTariffUrls[0],
            DecisionTitle = "Quyết định 2892/QĐ-BCT (Verified Test)"
        };
        var receivedCommands = new List<string>();

        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        await ipcServer.StartAsync((req, _) =>
        {
            receivedCommands.Add(req.Command);
            IpcResponse resp = req.Command switch
            {
                IpcCommands.PauseMonitoring => new IpcResponse(true, null, JsonSerializer.Serialize(new ServiceStatusDto("UserMode", false, dbPath, 10.0, 1000, DateTimeOffset.UtcNow, 4096, ["Sim"], IsMonitoringPaused: true), jsonOpts), req.CorrelationId),
                IpcCommands.ResumeMonitoring => new IpcResponse(true, null, JsonSerializer.Serialize(new ServiceStatusDto("UserMode", false, dbPath, 11.0, 1000, DateTimeOffset.UtcNow, 4096, ["Sim"], IsMonitoringPaused: false), jsonOpts), req.CorrelationId),
                IpcCommands.TriggerTariffCheck => new IpcResponse(true, null, JsonSerializer.Serialize(new TariffUpdateOutcome(TariffUpdateStatus.Updated, updatedTariff, updatedTariff.SourceUrl, "Updated from test.", DateTimeOffset.UtcNow), jsonOpts), req.CorrelationId),
                IpcCommands.ShutdownService => new IpcResponse(true, null, "true", req.CorrelationId),
                _ => new IpcResponse(false, "Unsupported", null, req.CorrelationId)
            };
            return Task.FromResult(resp);
        });

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            await using var ipc = new IpcPipeClient(pipeName, connectTimeoutMs: 3000);
            var toastSink = new InAppToastSink();
            var recordingSink = new RecordingAlertSink();
            var notifications = new NotificationService([toastSink, recordingSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(
                ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);

            // 1) IpcPipeClient Pause/Resume/Shutdown roundtrip via AppStateStore & direct client
            Assert.True(await store.PauseMonitoringAsync());
            Assert.True(store.IsMonitoringPaused);

            Assert.True(await store.ResumeMonitoringAsync());
            Assert.False(store.IsMonitoringPaused);

            // 2) Manual tray tariff check updates ActiveTariff and dispatches notification (even when invoked twice back-to-back)
            var outcome1 = await store.CheckTariffFromTrayAsync();
            Assert.Equal(TariffUpdateStatus.Updated, outcome1.Status);
            Assert.Equal(updatedTariff.VersionId, store.ActiveTariff.VersionId);
            Assert.Single(recordingSink.Received, a => a.Kind == AlertKind.TariffUpdated && a.Severity == AlertSeverity.Info);

            var outcome2 = await store.CheckTariffFromTrayAsync();
            Assert.Equal(TariffUpdateStatus.Updated, outcome2.Status);
            Assert.Equal(2, recordingSink.Received.Count(a => a.Kind == AlertKind.TariffUpdated));

            // 3) ShutdownService roundtrip
            Assert.True(await ipc.ShutdownServiceAsync());
            Assert.Contains(IpcCommands.PauseMonitoring, receivedCommands);
            Assert.Contains(IpcCommands.ResumeMonitoring, receivedCommands);
            Assert.Contains(IpcCommands.TriggerTariffCheck, receivedCommands);
            Assert.Contains(IpcCommands.ShutdownService, receivedCommands);

            // 4) Offline CheckTariffFromTrayAsync fallback notification
            await using var offlineIpc = new IpcPipeClient("WattScope.MissingPipe." + Guid.NewGuid().ToString("N"), connectTimeoutMs: 100);
            using var offlineStore = new AppStateStore(
                offlineIpc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            var offlineOutcome = await offlineStore.CheckTariffFromTrayAsync();
            Assert.Equal(TariffUpdateStatus.OfflineCachedFallback, offlineOutcome.Status);
            Assert.Contains(recordingSink.Received, a => a.Kind == AlertKind.TariffUpdated && a.Severity == AlertSeverity.Warning);

            // 5) Strings.vi-VN and Strings.en-US contain all Tray.*, Mini.*, and Dash.* keys
            var viDict = LoadCompiledBamlDictionary("resources/strings.vi-vn.baml");
            var enDict = LoadCompiledBamlDictionary("resources/strings.en-us.baml");

            string[] requiredKeys =
            [
                "Tray.ShowHide",
                "Tray.ToggleMini",
                "Tray.Sampling",
                "Tray.PauseMonitoring",
                "Tray.ResumeMonitoring",
                "Tray.ViewTodayStats",
                "Tray.CheckTariff",
                "Tray.StopService",
                "Tray.Exit",
                "Mini.AlwaysOnTop",
                "Mini.MonthCost",
                "Dash.MonthForecast",
                "Dash.CpuPower",
                "Dash.GpuPower",
                "Dash.OtherDcPower",
                "Dash.PeakPower",
                "Dash.AvgPower",
                "Dash.Uptime",
                "Dash.ActiveTariff"
            ];

            foreach (var key in requiredKeys)
            {
                Assert.True(viDict.Contains(key), $"Missing vi-VN key: {key}");
                Assert.True(enDict.Contains(key), $"Missing en-US key: {key}");
                var viText = Assert.IsType<string>(viDict[key]);
                var enText = Assert.IsType<string>(enDict[key]);
                Assert.False(string.IsNullOrWhiteSpace(viText), $"Empty vi-VN value for {key}");
                Assert.False(string.IsNullOrWhiteSpace(enText), $"Empty en-US value for {key}");
            }
        });
    }

    private static byte[] ReadCompiledBamlBytes(string bamlKey)
    {
        var asm = typeof(LocalizationService).Assembly;
        using var resStream = asm.GetManifestResourceStream("WattScope.g.resources")
            ?? throw new InvalidOperationException("WattScope.g.resources manifest stream not found.");
        using var reader = new ResourceReader(resStream);
        foreach (DictionaryEntry entry in reader)
        {
            if (entry.Key is string key &&
                string.Equals(key, bamlKey, StringComparison.OrdinalIgnoreCase) &&
                entry.Value is Stream bamlStream)
            {
                using var ms = new MemoryStream();
                bamlStream.CopyTo(ms);
                return ms.ToArray();
            }
        }

        throw new KeyNotFoundException($"Compiled BAML resource '{bamlKey}' not found in WattScope.g.resources.");
    }

    private static bool BamlContainsIdentifier(byte[] bamlBytes, string identifier)
    {
        var utf8 = Encoding.UTF8.GetBytes(identifier);
        if (bamlBytes.AsSpan().IndexOf(utf8) >= 0)
        {
            return true;
        }

        var utf16 = Encoding.Unicode.GetBytes(identifier);
        return bamlBytes.AsSpan().IndexOf(utf16) >= 0;
    }
}
