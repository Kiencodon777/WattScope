using System.Collections;
using System.Globalization;
using System.IO;
using System.Resources;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Baml2006;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using WattScope.Analytics;
using WattScope.BackgroundService;
using WattScope.BillingEngine;
using WattScope.Calibration;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Formatting;
using WattScope.Core.Models;
using WattScope.Database;
using WattScope.Notifications;
using WattScope.TariffUpdater;
using WattScope.UI;
using WattScope.UI.Controls;
using WattScope.UI.Converters;
using WattScope.UI.Services;
using WattScope.UI.ViewModels;
using WattScope.UI.Views;
using WattScope.UI.Windows;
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

    private sealed class WpfTestHost
    {
        public static readonly WpfTestHost Instance = new();
        public Dispatcher Dispatcher { get; }

        private WpfTestHost()
        {
            using var ready = new ManualResetEventSlim(false);
            Dispatcher? createdDispatcher = null;

            var thread = new Thread(() =>
            {
                createdDispatcher = Dispatcher.CurrentDispatcher;
                if (Application.Current is null)
                {
                    if (Application.ResourceAssembly is null)
                    {
                        try
                        {
                            Application.ResourceAssembly = typeof(MainWindow).Assembly;
                        }
                        catch (InvalidOperationException)
                        {
                        }
                    }

                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/WattScope;component/Themes/Dark.xaml", UriKind.Absolute) });
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/WattScope;component/Themes/Controls.xaml", UriKind.Absolute) });
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/WattScope;component/Themes/Styles.xaml", UriKind.Absolute) });
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/WattScope;component/Resources/Strings.vi-VN.xaml", UriKind.Absolute) });
                    app.Resources["BoolInvert"] = new BoolInvertConverter();
                    app.Resources["BoolVis"] = new BoolToVisibilityConverter();
                }

                ready.Set();
                Dispatcher.Run();
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            ready.Wait();
            Dispatcher = createdDispatcher!;
        }
    }

    private static Task RunOnStaAsync(Func<Task> action) =>
        WpfTestHost.Instance.Dispatcher.InvokeAsync(action).Task.Unwrap();

    private static async Task FlushDispatcherAsync() =>
        await Dispatcher.Yield(DispatcherPriority.Background);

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

    private static double RelativeLuminance(Color c)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    private static double ContrastRatio(Color a, Color b)
    {
        double l1 = RelativeLuminance(a);
        double l2 = RelativeLuminance(b);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    [Fact]
    public async Task UiIpcPipeClient_PersistentFastPollingAndIsolatedHeavyCalls_RoundtripCleanly()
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
            SystemBackgroundWatts = 12.0,
            UnallocatedWatts = 28.0,
            ValidTelemetryHours = 30.0,
            ValidTelemetryDays = 2,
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
                IpcCommands.GetRecentTimeline => new IpcResponse(true, null, JsonSerializer.Serialize(new TimelineSeriesResult([], [], 0.5, 120.0, 180.0, 1200m), jsonOpts), req.CorrelationId),
                "GetBillingSummary" => new IpcResponse(true, null, JsonSerializer.Serialize(billing, jsonOpts), req.CorrelationId),
                _ => new IpcResponse(false, "Unsupported", null, req.CorrelationId)
            };
            return Task.FromResult(resp);
        });

        await using var client = new IpcPipeClient(pipeName, connectTimeoutMs: 3000);

        // Multiple fast polls reuse persistent pipe without frame corruption
        for (int i = 0; i < 3; i++)
        {
            var snap = await client.GetLiveSnapshotAsync();
            Assert.NotNull(snap);
            Assert.Equal(155.0, snap!.Breakdown.PTotalWatts, precision: 2);
        }

        // Isolated heavy calls run concurrently/independently
        var timeline = await client.GetRecentTimelineAsync(new TimelineQuery(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, TimelineResolution.Minute));
        Assert.NotNull(timeline);
        Assert.Equal(0.5, timeline!.TotalEnergyKwh, precision: 2);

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
    public async Task UiThemesSystemColorsControlTemplatesAndContrast_AreValidAcrossDarkAndLight()
    {
        await RunOnStaAsync(() =>
        {
            var darkDict = LoadCompiledBamlDictionary("themes/dark.baml");
            var lightDict = LoadCompiledBamlDictionary("themes/light.baml");
            var controlsDict = LoadCompiledBamlDictionary("themes/controls.baml");
            var stylesDict = LoadCompiledBamlDictionary("themes/styles.baml");

            // Exact Dark Mode & Light Mode token checks
            Assert.Equal(Color.FromRgb(0x0B, 0x10, 0x18), (Color)darkDict["CanvasColor"]);
            Assert.Equal(Color.FromRgb(0xF1, 0xF5, 0xF9), (Color)darkDict["TextPrimaryColor"]);
            Assert.Equal(Color.FromRgb(0x5E, 0xE6, 0xB0), (Color)darkDict["AccentEmeraldColor"]);

            Assert.Equal(Color.FromRgb(0xF3, 0xF6, 0xFA), (Color)lightDict["CanvasColor"]);
            Assert.Equal(Color.FromRgb(0x0F, 0x17, 0x2A), (Color)lightDict["TextPrimaryColor"]);
            Assert.Equal(Color.FromRgb(0x05, 0x96, 0x69), (Color)lightDict["AccentEmeraldColor"]);

            // WCAG AA Contrast verification for Popups & Text in both Dark & Light
            var darkPopupBg = (Color)darkDict["GlassPopupColor"];
            var darkText = (Color)darkDict["TextPrimaryColor"];
            Assert.True(ContrastRatio(darkPopupBg, darkText) >= 4.5, "Dark popup contrast must be >= 4.5:1");

            var lightPopupBg = (Color)lightDict["GlassPopupColor"];
            var lightText = (Color)lightDict["TextPrimaryColor"];
            Assert.True(ContrastRatio(lightPopupBg, lightText) >= 4.5, "Light popup contrast must be >= 4.5:1");

            // SystemColors overrides must exist in BOTH Dark.xaml and Light.xaml
            object[] sysKeys =
            [
                SystemColors.WindowBrushKey,
                SystemColors.WindowTextBrushKey,
                SystemColors.HighlightBrushKey,
                SystemColors.HighlightTextBrushKey,
                SystemColors.InactiveSelectionHighlightBrushKey,
                SystemColors.InactiveSelectionHighlightTextBrushKey,
                SystemColors.ControlBrushKey,
                SystemColors.ControlTextBrushKey
            ];

            foreach (var key in sysKeys)
            {
                Assert.True(darkDict.Contains(key), $"Dark.xaml missing SystemColors override: {key}");
                Assert.True(lightDict.Contains(key), $"Light.xaml missing SystemColors override: {key}");
            }

            // Custom Style / ControlTemplate presence for all required controls
            Type[] requiredControlTypes =
            [
                typeof(ComboBox),
                typeof(ComboBoxItem),
                typeof(DatePicker),
                typeof(DatePickerTextBox),
                typeof(System.Windows.Controls.Calendar),
                typeof(CalendarDayButton),
                typeof(CalendarButton),
                typeof(ContextMenu),
                typeof(MenuItem),
                typeof(Separator),
                typeof(TextBox),
                typeof(PasswordBox),
                typeof(CheckBox),
                typeof(RadioButton),
                typeof(ScrollBar),
                typeof(ScrollViewer),
                typeof(ToolTip),
                typeof(DataGrid),
                typeof(DataGridRow),
                typeof(DataGridColumnHeader),
                typeof(DataGridCell),
                typeof(ToggleButton),
                typeof(Slider),
                typeof(ProgressBar),
                typeof(Expander)
            ];

            foreach (var t in requiredControlTypes)
            {
                Assert.True(controlsDict.Contains(t), $"Controls.xaml missing implicit Style/ControlTemplate for {t.Name}");
            }

            Assert.True(stylesDict.Contains("AccentButtonStyle"));
            Assert.True(stylesDict.Contains("GlassButtonStyle"));
            Assert.True(stylesDict.Contains("DangerButtonStyle"));

            // Localization parity & ThemeService motion checks
            var viDict = LoadCompiledBamlDictionary("resources/strings.vi-vn.baml");
            var enDict = LoadCompiledBamlDictionary("resources/strings.en-us.baml");
            foreach (var key in new[]
            {
                "Nav.Overview", "Nav.Devices", "Nav.History", "Nav.Billing", "Nav.Settings",
                "Mode.Simple", "Mode.Advanced",
                "Tray.OpenUi", "Tray.CloseUiKeepBg", "Tray.Exit", "Tray.StopService",
                "Tariff.ReferenceSeedBadge", "Tariff.VerifiedBadge",
                "Common.CollectingData", "Common.Uncalibrated"
            })
            {
                Assert.True(viDict.Contains(key), $"Strings.vi-VN missing {key}");
                Assert.True(enDict.Contains(key), $"Strings.en-US missing {key}");
            }

            using var theme = new ThemeService();
            theme.Initialize(ThemePreference.Dark, reduceMotion: false, enableDwmBackdrop: false);
            Assert.True(theme.IsDarkActive);
            Assert.True(theme.TransitionDuration <= TimeSpan.FromMilliseconds(160));

            theme.SetReduceMotion(true);
            Assert.Equal(TimeSpan.Zero, theme.TransitionDuration);

            theme.SetThemePreference(ThemePreference.Light);
            Assert.False(theme.IsDarkActive);

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task MainViewModel_FiveNavItems_SimpleModeGuardrails_AndSidebarCollapse()
    {
        var dbPath = Path.Combine(_tempDir, "main_vm.db");
        var backupDir = Path.Combine(_tempDir, "main_backups");
        var pipeName = "WattScope.MainVm." + Guid.NewGuid().ToString("N");
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        var snap = new LiveSnapshotDto
        {
            Breakdown = new PowerBreakdown
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                PDcWatts = 100.0,
                PPcAcWatts = 125.0,
                PPsuLossWatts = 25.0,
                PMonitorsWatts = 20.0,
                PTotalWatts = 145.0,
                PsuEfficiency = 0.80,
                PsuLoadFraction = 0.25,
                OperatingMode = OperatingMode.SoftwareEstimation,
                OverallMeasurementType = MeasurementType.Estimated,
                OverallConfidence = ConfidenceInfo.Medium()
            },
            ActivePowerState = PowerStateKind.BrowsingOrOffice,
            CollectorMode = "UserMode"
        };

        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        await ipcServer.StartAsync((req, _) =>
        {
            if (req.Command == IpcCommands.GetLiveSnapshot)
            {
                return Task.FromResult(new IpcResponse(true, null, JsonSerializer.Serialize(snap, jsonOpts), req.CorrelationId));
            }
            return Task.FromResult(new IpcResponse(false, "Unsupported", null, req.CorrelationId));
        });

        await RunOnStaAsync(async () =>
        {
            var navValues = Enum.GetValues<NavPage>();
            Assert.Equal(5, navValues.Length);

            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            var forecaster = new EnergyForecasterAndSimulator(billingEngine);
            var advisor = new SmartInsightsAdvisor();
            var calService = new CalibrationService();
            using var tariffUpdater = new EvnTariffUpdater(new TariffUpdaterOptions { OfficialUrls = Array.Empty<string>() });
            await using var ipc = new IpcPipeClient(pipeName, connectTimeoutMs: 2000);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, false, false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            await store.PollOnceAsync();

            var overviewVm = new OverviewViewModel(store, theme, loc, db, ipc, analytics, forecaster, advisor);
            var devicesVm = new DevicesViewModel(store, ipc, db, calService, theme, loc);
            var historyVm = new HistoryViewModel(store, ipc, db, theme, loc);
            var billingVm = new BillingPageViewModel(store, ipc, db, analytics, billingEngine, forecaster, tariffUpdater, loc);
            var settingsVm = new SettingsViewModel(store, theme, loc, ipc, db, analytics, calService, new ReportExporter(), hostLauncher);

            using var mainVm = new MainViewModel(store, theme, loc, overviewVm, devicesVm, historyVm, billingVm, settingsVm);

            // Simple Mode default: zero raw enum / provider / IPC exposure
            Assert.False(mainVm.IsAdvancedMode);
            Assert.Equal("Đang theo dõi", mainVm.CollectorBadge);
            Assert.DoesNotContain("SoftwareEstimation", mainVm.StatusBannerText, StringComparison.Ordinal);
            Assert.DoesNotContain("BrowsingOrOffice", mainVm.StatusBannerText, StringComparison.Ordinal);
            Assert.Contains("145,0 W", mainVm.StatusBannerText, StringComparison.Ordinal);

            // Responsive sidebar auto-collapse < 1060px
            mainVm.UpdateSidebarForWidth(980);
            Assert.True(mainVm.IsSidebarCollapsed);
            mainVm.UpdateSidebarForWidth(1280);
            Assert.False(mainVm.IsSidebarCollapsed);

            // Navigation switches CurrentPageViewModel cleanly across all 5 destinations
            mainVm.NavigateCommand.Execute(NavPage.Devices);
            Assert.Same(devicesVm, mainVm.CurrentPageViewModel);
            mainVm.NavigateCommand.Execute(NavPage.History);
            Assert.Same(historyVm, mainVm.CurrentPageViewModel);
            mainVm.NavigateCommand.Execute(NavPage.Billing);
            Assert.Same(billingVm, mainVm.CurrentPageViewModel);
            mainVm.NavigateCommand.Execute(NavPage.Settings);
            Assert.Same(settingsVm, mainVm.CurrentPageViewModel);
            mainVm.NavigateCommand.Execute(NavPage.Overview);
            Assert.Same(overviewVm, mainVm.CurrentPageViewModel);
        });
    }

    [Fact]
    public async Task OverviewViewModel_InsufficientDataShowsCollectingData_AndSufficientDataFormatsVnd()
    {
        var dbPath = Path.Combine(_tempDir, "overview_test.db");
        var backupDir = Path.Combine(_tempDir, "overview_backups");
        var pipeName = "WattScope.OverviewTest." + Guid.NewGuid().ToString("N");
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var breakdown = new PowerBreakdown
        {
            TimestampUtc = now,
            PDcWatts = 120.0,
            PPcAcWatts = 145.0,
            PPsuLossWatts = 25.0,
            PMonitorsWatts = 20.0,
            PExternalWatts = 0.0,
            PTotalWatts = 165.0,
            PsuEfficiency = 0.827,
            PsuLoadFraction = 0.30,
            OperatingMode = OperatingMode.SoftwareEstimation,
            OverallMeasurementType = MeasurementType.Estimated,
            OverallConfidence = ConfidenceInfo.Medium(),
            ComponentSamples =
            [
                new TelemetrySample
                {
                    DeviceId = "cpu0", ComponentId = "cpu0", SensorId = "cpu:pkg", SensorName = "CPU Package",
                    Provider = "Sim", Category = ComponentCategory.CpuPackage, PowerWatts = 40.0,
                    MeasurementScope = MeasurementScope.CpuPackage, MeasurementType = MeasurementType.HardwareReported,
                    Confidence = ConfidenceInfo.High(), Status = SensorStatus.Ok
                },
                new TelemetrySample
                {
                    DeviceId = "gpu0", ComponentId = "gpu0", SensorId = "gpu:board", SensorName = "GPU Board",
                    Provider = "Sim", Category = ComponentCategory.GpuBoard, PowerWatts = 60.0,
                    MeasurementScope = MeasurementScope.GpuBoard, MeasurementType = MeasurementType.Estimated,
                    Confidence = ConfidenceInfo.Medium(), Status = SensorStatus.Ok
                }
            ]
        };

        var snapInsufficient = new LiveSnapshotDto
        {
            Breakdown = breakdown,
            TodayEnergyKwh = 0.588,
            TodayCostVnd = 1250m,
            MonthEnergyKwh = 0.588,
            MonthCostVnd = 1250m,
            ActivePowerState = PowerStateKind.Idle,
            ValidTelemetryHours = 6.5,
            ValidTelemetryDays = 1,
            FirstTelemetryDateInCycle = DateOnly.FromDateTime(now.DateTime)
        };

        var snapSufficient = snapInsufficient with
        {
            MonthEnergyKwh = 45.0,
            MonthCostVnd = 120_000m,
            ValidTelemetryHours = 72.0,
            ValidTelemetryDays = 3,
            FirstTelemetryDateInCycle = DateOnly.FromDateTime(now.DateTime).AddDays(-2)
        };

        bool returnSufficient = false;
        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        await ipcServer.StartAsync((req, _) =>
        {
            if (req.Command == IpcCommands.GetLiveSnapshot)
            {
                var dto = returnSufficient ? snapSufficient : snapInsufficient;
                return Task.FromResult(new IpcResponse(true, null, JsonSerializer.Serialize(dto, jsonOpts), req.CorrelationId));
            }
            return Task.FromResult(new IpcResponse(false, "Unsupported", null, req.CorrelationId));
        });

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            var forecaster = new EnergyForecasterAndSimulator(billingEngine);
            var advisor = new SmartInsightsAdvisor();
            await using var ipc = new IpcPipeClient(pipeName, connectTimeoutMs: 2000);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, false, false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            await store.PollOnceAsync();

            using var overviewVm = new OverviewViewModel(store, theme, loc, db, ipc, analytics, forecaster, advisor);

            // 1) Insufficient telemetry (< 24h / < 2 days) -> "Đang thu thập dữ liệu." and no insights
            Assert.False(overviewVm.HasSufficientForecastData);
            Assert.Equal("Đang thu thập dữ liệu.", overviewVm.MonthEndForecastMainText);
            Assert.False(overviewVm.HasSufficientInsights);
            Assert.DoesNotContain("VNĐ", overviewVm.TodayCostText, StringComparison.Ordinal);
            Assert.EndsWith("đ", overviewVm.TodayCostText, StringComparison.Ordinal);

            // 2) Sufficient telemetry -> forecast projected & formatted with đ
            returnSufficient = true;
            await store.PollOnceAsync();
            await FlushDispatcherAsync();
            Assert.True(overviewVm.HasSufficientForecastData);
            Assert.EndsWith("đ", overviewVm.MonthEndForecastMainText, StringComparison.Ordinal);
            Assert.DoesNotContain("VNĐ", overviewVm.MonthEndForecastMainText, StringComparison.Ordinal);
            Assert.True(overviewVm.ComponentAllocations.Count >= 5);
        });
    }

    [Fact]
    public async Task DevicesViewModel_GroupsAppsByNormalizedName_UsesUnallocatedWatts_AndShowsUncalibratedPsu()
    {
        var dbPath = Path.Combine(_tempDir, "devices_vm_test.db");
        var backupDir = Path.Combine(_tempDir, "devices_vm_backups");
        var pipeName = "WattScope.DevicesVmTest." + Guid.NewGuid().ToString("N");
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
            PMonitorsWatts = 16.0,
            PExternalWatts = 0.0,
            PTotalWatts = 166.0,
            PsuEfficiency = 0.85,
            PsuLoadFraction = 0.30,
            OperatingMode = OperatingMode.SoftwareEstimation,
            OverallMeasurementType = MeasurementType.Estimated,
            OverallConfidence = ConfidenceInfo.Medium(),
            DeduplicationNotes = ["Excluded raw CPU core sensors covered by CPU Package."]
        };

        var snap = new LiveSnapshotDto
        {
            Breakdown = breakdown,
            TopApps =
            [
                new AppEnergySample(now, "chrome.exe", 1001, 8.0, 2.0, 0, 400, 18.0, 5.0),
                new AppEnergySample(now, "chrome.exe", 1002, 5.0, 1.0, 0, 300, 12.0, 3.0),
                new AppEnergySample(now, "chrome.exe", 1003, 3.0, 0.5, 0, 250, 10.0, 2.0),
                new AppEnergySample(now, "renderstudio.exe", 2001, 20.0, 30.0, 0, 900, 70.0, 15.0)
            ],
            SystemBackgroundWatts = 14.2,
            UnallocatedWatts = 25.8,
            ActivePowerState = PowerStateKind.BrowsingOrOffice,
            CollectorMode = "UserMode"
        };

        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        await ipcServer.StartAsync((req, _) =>
        {
            if (req.Command == IpcCommands.GetLiveSnapshot)
            {
                return Task.FromResult(new IpcResponse(true, null, JsonSerializer.Serialize(snap, jsonOpts), req.CorrelationId));
            }
            return Task.FromResult(new IpcResponse(false, "Unsupported", null, req.CorrelationId));
        });

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            var calService = new CalibrationService();
            await using var ipc = new IpcPipeClient(pipeName, connectTimeoutMs: 2000);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, false, false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            await store.PollOnceAsync();

            using var devicesVm = new DevicesViewModel(store, ipc, db, calService, theme, loc);
            await devicesVm.OnActivatedAsync();

            // PSU uncalibrated status
            Assert.False(devicesVm.IsPsuCalibrated);
            Assert.Equal("Chưa hiệu chỉnh", devicesVm.PsuCalibrationBadgeText);

            // Apps grouped by normalized name (3 chrome PIDs -> 1 Google Chrome row with 3 children)
            var chromeGroup = devicesVm.AppGroups.FirstOrDefault(g => g.AppName == "Google Chrome");
            Assert.NotNull(chromeGroup);
            Assert.Equal(3, chromeGroup!.ProcessCount);
            Assert.Equal("(3)", chromeGroup.ProcessCountBadge);
            Assert.Equal(40.0, chromeGroup.AttributedWatts, precision: 2);
            Assert.Equal(3, chromeGroup.ChildProcesses.Count);

            // Conservation with M2 SystemBackgroundWatts & UnallocatedWatts
            Assert.Equal(150.0, devicesVm.TotalPcAcWatts, precision: 2);
            Assert.Equal(110.0, devicesVm.AppsSumWatts, precision: 2);
            Assert.Equal(14.2, devicesVm.SystemBackgroundWatts, precision: 2);
            Assert.Equal(25.8, devicesVm.UnallocatedWatts, precision: 2);
        });
    }

    [Fact]
    public async Task InteractivePowerChart_BreaksLineAcrossGaps_SupportsChartMetric_AndHistoryDrilldown()
    {
        var dbPath = Path.Combine(_tempDir, "history_test.db");
        var backupDir = Path.Combine(_tempDir, "history_backups");
        var deadPipe = "WattScope.Offline." + Guid.NewGuid().ToString("N");

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        var t0 = new DateTimeOffset(2026, 12, 18, 1, 0, 0, TimeSpan.Zero); // 08:00 +07
        var buckets = new List<RollupBucket>
        {
            new(t0, 100, 90, 110, 100, 250m, "v1", 60),
            new(t0.AddMinutes(1), 110, 95, 120, 110, 275m, "v1", 60),
            // 3-hour sleep gap here!
            new(t0.AddHours(3), 140, 130, 150, 140, 350m, "v1", 60),
            new(t0.AddHours(3).AddMinutes(1), 145, 135, 155, 145, 360m, "v1", 60)
        };
        var gaps = new List<EnergyGapRecord>
        {
            new("gap-1", t0.AddMinutes(2), t0.AddHours(3).AddMinutes(-1), EnergyGapReason.SleepOrHibernate, false, "Sleep")
        };

        var segments = InteractivePowerChart.ComputeContiguousSegments(buckets, gaps, out long thresholdMs, out _);
        Assert.True(thresholdMs >= 15_000L);
        Assert.Equal(2, segments.Count);
        Assert.Equal((0, 1), segments[0]);
        Assert.Equal((2, 3), segments[1]);

        // Also test implicit large time break (> 3x expected interval) even without EnergyGapRecord
        var implicitSegments = InteractivePowerChart.ComputeContiguousSegments(buckets, null, out _, out var detectedBreaks);
        Assert.Equal(2, implicitSegments.Count);
        Assert.Single(detectedBreaks);

        // Vietnam-timezone daily aggregation collapses same-day +07 buckets
        var daily = HistoryViewModel.AggregateByVietnamCalendarDay(buckets);
        Assert.Single(daily);
        Assert.Equal(495.0, daily[0].EnergyWh, precision: 2);

        await RunOnStaAsync(async () =>
        {
            var chart = new InteractivePowerChart
            {
                Metric = ChartMetric.Kwh,
                LanguageCode = "vi-VN",
                Buckets = buckets,
                Gaps = gaps
            };
            Assert.Equal(ChartMetric.Kwh, chart.Metric);

            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            await using var ipc = new IpcPipeClient(deadPipe, connectTimeoutMs: 100);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, false, false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            using var historyVm = new HistoryViewModel(store, ipc, db, theme, loc);

            Assert.Equal(8, historyVm.PresetOptions.Count);
            historyVm.SetMetricCommand.Execute("Vnd");
            Assert.Equal(ChartMetric.Vnd, historyVm.SelectedMetric);

            historyVm.SelectBucket(buckets[2]);
            Assert.True(historyVm.HasSelectedDay);
            Assert.Contains("18/12/2026", historyVm.SelectedDayTitle);
        });
    }

    [Fact]
    public void InteractivePowerChart_BreaksLineWhenRecordedGapSitsBetweenEqualCadenceBuckets_OrTwoBuckets()
    {
        var t0 = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

        // Case 1: Uniform 1-minute cadence where a 30s MonitoringPaused gap sits strictly between bucket[1] and bucket[2]
        var equalCadenceBuckets = new List<RollupBucket>
        {
            new(t0, 100, 90, 110, 10, 20m, "v1", 60),
            new(t0.AddMinutes(1), 105, 95, 115, 10, 20m, "v1", 60),
            new(t0.AddMinutes(2), 120, 110, 130, 12, 24m, "v1", 60),
            new(t0.AddMinutes(3), 125, 115, 135, 12, 24m, "v1", 60)
        };
        var gapBetween = new List<EnergyGapRecord>
        {
            new("gap-mid", t0.AddMinutes(1).AddSeconds(15), t0.AddMinutes(1).AddSeconds(45), EnergyGapReason.MonitoringPaused, false, "Paused 30s")
        };

        var segsEqual = InteractivePowerChart.ComputeContiguousSegments(equalCadenceBuckets, gapBetween, out _, out _);
        Assert.Equal(2, segsEqual.Count);
        Assert.Equal((0, 1), segsEqual[0]);
        Assert.Equal((2, 3), segsEqual[1]);

        // Case 2: Only 2 buckets separated by a recorded SleepOrHibernate gap
        var twoBuckets = new List<RollupBucket>
        {
            new(t0, 100, 90, 110, 10, 20m, "v1", 60),
            new(t0.AddMinutes(5), 120, 110, 130, 12, 24m, "v1", 60)
        };
        var gapTwo = new List<EnergyGapRecord>
        {
            new("gap-two", t0.AddMinutes(1), t0.AddMinutes(4), EnergyGapReason.SleepOrHibernate, false, "Sleep 3m")
        };

        var segsTwo = InteractivePowerChart.ComputeContiguousSegments(twoBuckets, gapTwo, out _, out _);
        Assert.Equal(2, segsTwo.Count);
        Assert.Equal((0, 0), segsTwo[0]);
        Assert.Equal((1, 1), segsTwo[1]);
    }

    [Fact]
    public async Task BillingPageViewModel_EditableBudgetAndInputs_Evn2892_AndReconciliation()
    {
        var dbPath = Path.Combine(_tempDir, "billing_v2.db");
        var backupDir = Path.Combine(_tempDir, "billing_v2_backups");
        var deadPipe = "WattScope.BillingOffline." + Guid.NewGuid().ToString("N");

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            var forecaster = new EnergyForecasterAndSimulator(billingEngine);
            using var tariffUpdater = new EvnTariffUpdater(new TariffUpdaterOptions { OfficialUrls = Array.Empty<string>() });
            await using var ipc = new IpcPipeClient(deadPipe, connectTimeoutMs: 100);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, false, false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            using var billingVm = new BillingPageViewModel(store, ipc, db, analytics, billingEngine, forecaster, tariffUpdater, loc);

            await billingVm.OnActivatedAsync();
            Assert.Equal(EvnReferenceSeeds.Decision2892VersionId, billingVm.ActiveVersionId);
            Assert.Equal("8%", billingVm.VatRateText);
            Assert.Contains("Sai lệch = 0 đ", billingVm.ReconciliationNote);

            // Edit inputs and persist
            billingVm.MonthlyBudgetVnd = 750_000m;
            billingVm.BaseHouseholdMonthlyKwh = 250m;
            billingVm.FixedRateVnd = 3500m;
            billingVm.IncludeVat = false;
            billingVm.BillingCycleStartDay = 15;
            await billingVm.SaveBillingSettingsCommand.ExecuteAsync(null);

            var persisted = await db.LoadSettingsAsync();
            Assert.Equal(750_000m, persisted.Alerts.MonthlyBudgetVnd);
            Assert.Equal(250m, persisted.BaseHouseholdMonthlyKwh);
            Assert.Equal(3500m, persisted.FixedRateVnd);
            Assert.False(persisted.IncludeVat);
            Assert.Equal(15, persisted.BillingCycleStartDay);
        });
    }

    [Fact]
    public async Task SettingsViewModel_NeverAutoSwitchesToHardwareMeasurement_AndConditionalSmartMeterVisibility()
    {
        var dbPath = Path.Combine(_tempDir, "settings_v2.db");
        var backupDir = Path.Combine(_tempDir, "settings_v2_backups");
        var deadPipe = "WattScope.SettingsOffline." + Guid.NewGuid().ToString("N");

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            var calService = new CalibrationService();
            await using var ipc = new IpcPipeClient(deadPipe, connectTimeoutMs: 100);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, false, false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            using var settingsVm = new SettingsViewModel(store, theme, loc, ipc, db, analytics, calService, new ReportExporter(), hostLauncher);

            // 1) Never auto-switch to HardwareMeasurement when no meter connected
            settingsVm.SmartMeterEnabled = false;
            settingsVm.SelectedOperatingMode = OperatingMode.HardwareMeasurement;
            Assert.Equal(OperatingMode.SoftwareEstimation, settingsVm.SelectedOperatingMode);
            Assert.False(string.IsNullOrWhiteSpace(settingsVm.MeasurementModeWarning));

            // 2) Conditional SmartMeter fields visibility
            Assert.False(settingsVm.ShowSmartMeterFields);
            Assert.False(settingsVm.ShowSmartMeterNetworkFields);

            settingsVm.SmartMeterEnabled = true;
            settingsVm.SelectedSmartMeterProvider = SmartMeterProviderType.HomeAssistant;
            Assert.True(settingsVm.ShowSmartMeterFields);
            Assert.True(settingsVm.ShowSmartMeterNetworkFields);
            Assert.False(settingsVm.ShowSmartMeterPortField);
            Assert.True(settingsVm.ShowSmartMeterTopicOrEntityField);
            Assert.True(settingsVm.ShowSmartMeterAuthFields);

            settingsVm.SelectedSmartMeterProvider = SmartMeterProviderType.UsbHidUps;
            Assert.True(settingsVm.ShowSmartMeterFields);
            Assert.False(settingsVm.ShowSmartMeterNetworkFields);
            Assert.False(settingsVm.ShowSmartMeterPortField);
            Assert.False(settingsVm.ShowSmartMeterTopicOrEntityField);

            // 3) Offline DB integrity fallback
            await settingsVm.RunIntegrityCheckCommand.ExecuteAsync(null);
            Assert.StartsWith("PASS", settingsVm.IntegrityStatusText);
        });
    }

    [Fact]
    public async Task AppStateStore_UiUnloadPausesPolling_MiniMonitor_And_AllV2BamlsValid()
    {
        var dbPath = Path.Combine(_tempDir, "mini_v2.db");
        var backupDir = Path.Combine(_tempDir, "mini_v2_backups");
        var pipeName = "WattScope.MiniV2." + Guid.NewGuid().ToString("N");
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        var snap = new LiveSnapshotDto
        {
            Breakdown = new PowerBreakdown
            {
                TimestampUtc = DateTimeOffset.UtcNow,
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
            CollectorMode = "UserMode"
        };

        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        await ipcServer.StartAsync((req, _) =>
        {
            if (req.Command == IpcCommands.GetLiveSnapshot)
            {
                return Task.FromResult(new IpcResponse(true, null, JsonSerializer.Serialize(snap, jsonOpts), req.CorrelationId));
            }
            return Task.FromResult(new IpcResponse(false, "Unsupported", null, req.CorrelationId));
        });

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            await using var ipc = new IpcPipeClient(pipeName, connectTimeoutMs: 2000);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, false, false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            store.SetUiActive(false);
            Assert.False(store.IsUiActive);
            store.SetUiActive(true);
            Assert.True(store.IsUiActive);

            await store.PollOnceAsync();

            using var miniVm = new MiniMonitorViewModel(store, loc, theme);
            Assert.Equal(WattScopeFormatter.FormatWatts(32.4, "vi-VN"), miniVm.CpuWattsText[5..]);
            Assert.Contains("123.456 đ", miniVm.MonthCostText);
            Assert.DoesNotContain("VNĐ", miniVm.MonthCostText);

            loc.SetLanguage("en-US");
            Assert.Contains("123,456 đ", miniVm.MonthCostText);

            // FirstRun 3-step wizard test
            var firstRunVm = new FirstRunViewModel(store, loc, theme, hostLauncher);
            Assert.True(firstRunVm.IsStep1);
            firstRunVm.NextStepCommand.Execute(null);
            Assert.True(firstRunVm.IsStep2);
            firstRunVm.NextStepCommand.Execute(null);
            Assert.True(firstRunVm.IsStep3);
        });

        // Verify all compiled V2 BAML views/windows exist cleanly in WattScope.g.resources
        foreach (var bamlKey in new[]
        {
            "mainwindow.baml",
            "windows/minimonitorwindow.baml",
            "windows/firstrunwindow.baml",
            "views/overviewview.baml",
            "views/devicesview.baml",
            "views/historyview.baml",
            "views/billingpageview.baml",
            "views/settingsview.baml"
        })
        {
            var bytes = ReadCompiledBamlBytes(bamlKey);
            Assert.True(bytes.Length > 0, $"Expected non-empty {bamlKey}");
        }
    }

    [Fact]
    public async Task AllV2ViewsAndWindows_InitializeComponentAndMeasure_InDarkAndLightThemes()
    {
        var dbPath = Path.Combine(_tempDir, "all_views_test.db");
        var backupDir = Path.Combine(_tempDir, "all_views_backups");
        var deadPipe = "WattScope.AllViewsOffline." + Guid.NewGuid().ToString("N");

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        await RunOnStaAsync(() =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            var forecaster = new EnergyForecasterAndSimulator(billingEngine);
            var advisor = new SmartInsightsAdvisor();
            var calService = new CalibrationService();
            using var tariffUpdater = new EvnTariffUpdater(new TariffUpdaterOptions { OfficialUrls = Array.Empty<string>() });
            var ipc = new IpcPipeClient(deadPipe, connectTimeoutMs: 100);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, reduceMotion: false, enableDwmBackdrop: false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);

            var overviewVm = new OverviewViewModel(store, theme, loc, db, ipc, analytics, forecaster, advisor);
            var devicesVm = new DevicesViewModel(store, ipc, db, calService, theme, loc);
            var historyVm = new HistoryViewModel(store, ipc, db, theme, loc);
            var billingVm = new BillingPageViewModel(store, ipc, db, analytics, billingEngine, forecaster, tariffUpdater, loc);
            var settingsVm = new SettingsViewModel(store, theme, loc, ipc, db, analytics, calService, new ReportExporter(), hostLauncher);
            using var mainVm = new MainViewModel(store, theme, loc, overviewVm, devicesVm, historyVm, billingVm, settingsVm);
            var miniVm = new MiniMonitorViewModel(store, loc, theme);
            var firstRunVm = new FirstRunViewModel(store, loc, theme, hostLauncher);

            var mainWindow = new MainWindow(mainVm, store, theme);
            var miniWindow = new MiniMonitorWindow(miniVm);
            var firstRunWindow = new FirstRunWindow(firstRunVm, theme);

            UserControl[] views =
            [
                new OverviewView { DataContext = overviewVm },
                new DevicesView { DataContext = devicesVm },
                new HistoryView { DataContext = historyVm },
                new BillingPageView { DataContext = billingVm },
                new SettingsView { DataContext = settingsVm }
            ];

            try
            {
                foreach (var view in views)
                {
                    view.Measure(new Size(1280, 720));
                    view.Arrange(new Rect(0, 0, 1280, 720));
                    Assert.True(view.DesiredSize.Width >= 0);
                }

                mainWindow.Measure(new Size(1280, 720));
                miniWindow.Measure(new Size(368, 156));
                firstRunWindow.Measure(new Size(580, 470));

                // Switch to Light theme and en-US and verify re-measure
                theme.SetThemePreference(ThemePreference.Light);
                loc.SetLanguage("en-US");
                foreach (var view in views)
                {
                    view.Measure(new Size(1280, 720));
                    view.Arrange(new Rect(0, 0, 1280, 720));
                }
            }
            finally
            {
                mainWindow.AllowRealClose = true;
                mainWindow.Close();
                miniWindow.Close();
                firstRunWindow.Close();
            }

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ThemeAndLocalizationService_ReplaceAppXamlPreloadedMergedDictionaries_Cleanly()
    {
        await RunOnStaAsync(() =>
        {
            var app = Application.Current!;
            // Reset Application.Current.Resources.MergedDictionaries to exact App.xaml startup order
            app.Resources.MergedDictionaries.Clear();
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/WattScope;component/Themes/Dark.xaml", UriKind.Absolute) });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/WattScope;component/Themes/Controls.xaml", UriKind.Absolute) });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/WattScope;component/Themes/Styles.xaml", UriKind.Absolute) });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/WattScope;component/Resources/Strings.vi-VN.xaml", UriKind.Absolute) });

            // Fresh ThemeService with _currentThemeDict == null must remove App.xaml-preloaded Dark.xaml when switching to Light
            using var theme = new ThemeService();
            theme.Initialize(ThemePreference.Light, reduceMotion: false, enableDwmBackdrop: false);
            Assert.False(theme.IsDarkActive);

            var lightCanvas = Assert.IsType<SolidColorBrush>(app.Resources["CanvasBrush"]);
            var lightText = Assert.IsType<SolidColorBrush>(app.Resources["TextPrimaryBrush"]);
            Assert.Equal(Color.FromRgb(0xF3, 0xF6, 0xFA), lightCanvas.Color);
            Assert.Equal(Color.FromRgb(0x0F, 0x17, 0x2A), lightText.Color);

            // MeasurementTypeToBrushConverter must return WCAG AA Light brush (not pale #5EE6B0) in Light Mode
            var measConverter = new MeasurementTypeToBrushConverter();
            var extLightBrush = Assert.IsType<SolidColorBrush>(measConverter.Convert(MeasurementType.ExternalMeasured, typeof(Brush), string.Empty, CultureInfo.InvariantCulture));
            Assert.Equal(Color.FromRgb(0x04, 0x78, 0x57), extLightBrush.Color);

            // Switching back to Dark restores #0B1018 / #F1F5F9
            theme.SetThemePreference(ThemePreference.Dark);
            Assert.True(theme.IsDarkActive);
            var darkCanvas = Assert.IsType<SolidColorBrush>(app.Resources["CanvasBrush"]);
            var darkText = Assert.IsType<SolidColorBrush>(app.Resources["TextPrimaryBrush"]);
            Assert.Equal(Color.FromRgb(0x0B, 0x10, 0x18), darkCanvas.Color);
            Assert.Equal(Color.FromRgb(0xF1, 0xF5, 0xF9), darkText.Color);

            // Fresh LocalizationService with _currentStringsDict == null must remove App.xaml-preloaded Strings.vi-VN.xaml
            var loc = new LocalizationService();
            loc.SetLanguage("en-US");
            Assert.Equal("Overview", app.Resources["Nav.Overview"]);

            loc.SetLanguage("vi-VN");
            Assert.Equal("Tổng quan", app.Resources["Nav.Overview"]);

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task DatePicker_CalendarStyle_UsesNonWhiteDarkPopup_And_SimpleToggleIsChecked()
    {
        var dbPath = Path.Combine(_tempDir, "dp_dark_test.db");
        var backupDir = Path.Combine(_tempDir, "dp_dark_backups");
        var deadPipe = "WattScope.DpDark." + Guid.NewGuid().ToString("N");

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        await RunOnStaAsync(() =>
        {
            var app = Application.Current!;
            app.Resources.MergedDictionaries.Clear();
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/WattScope;component/Themes/Dark.xaml", UriKind.Absolute) });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/WattScope;component/Themes/Controls.xaml", UriKind.Absolute) });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/WattScope;component/Themes/Styles.xaml", UriKind.Absolute) });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/WattScope;component/Resources/Strings.vi-VN.xaml", UriKind.Absolute) });

            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, reduceMotion: false, enableDwmBackdrop: false);

            var dp = new DatePicker { SelectedDate = new DateTime(2026, 12, 19) };
            dp.BeginInit();
            dp.EndInit();
            dp.Measure(new Size(200, 40));
            dp.Arrange(new Rect(0, 0, 200, 40));
            dp.ApplyTemplate();
            Assert.NotNull(dp.CalendarStyle);

            var cal = new System.Windows.Controls.Calendar { Style = dp.CalendarStyle };
            cal.BeginInit();
            cal.EndInit();
            cal.Measure(new Size(320, 320));
            cal.Arrange(new Rect(0, 0, 320, 320));
            cal.ApplyTemplate();
            var calBg = Assert.IsType<SolidColorBrush>(cal.Background);
            // Dark mode GlassPopupBrush must NEVER be bright Aero2 white (#FFFFFF)
            Assert.True(calBg.Color.R < 50 && calBg.Color.G < 50 && calBg.Color.B < 70,
                $"Expected dark popup calendar background, got {calBg.Color}");

            // MainWindow Simple Mode toggle ("Cơ bản") must be IsChecked=true when IsAdvancedMode=false
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            var forecaster = new EnergyForecasterAndSimulator(billingEngine);
            var advisor = new SmartInsightsAdvisor();
            var calService = new CalibrationService();
            using var tariffUpdater = new EvnTariffUpdater(new TariffUpdaterOptions { OfficialUrls = Array.Empty<string>() });
            var ipc = new IpcPipeClient(deadPipe, connectTimeoutMs: 100);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            var overviewVm = new OverviewViewModel(store, theme, loc, db, ipc, analytics, forecaster, advisor);
            var devicesVm = new DevicesViewModel(store, ipc, db, calService, theme, loc);
            var historyVm = new HistoryViewModel(store, ipc, db, theme, loc);
            var billingVm = new BillingPageViewModel(store, ipc, db, analytics, billingEngine, forecaster, tariffUpdater, loc);
            var settingsVm = new SettingsViewModel(store, theme, loc, ipc, db, analytics, calService, new ReportExporter(), hostLauncher);
            using var mainVm = new MainViewModel(store, theme, loc, overviewVm, devicesVm, historyVm, billingVm, settingsVm);
            Assert.False(mainVm.IsAdvancedMode);

            var mainWindow = new MainWindow(mainVm, store, theme)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            try
            {
                mainWindow.Show();
                mainWindow.UpdateLayout();

                var radios = FindVisualChildren<RadioButton>(mainWindow).ToList();
                var simpleRadio = radios.FirstOrDefault(r => Equals(r.Content, "Cơ bản"));
                var advRadio = radios.FirstOrDefault(r => Equals(r.Content, "Nâng cao"));
                Assert.NotNull(simpleRadio);
                Assert.NotNull(advRadio);
                Assert.True(simpleRadio!.IsChecked == true);
                Assert.False(advRadio!.IsChecked == true);

                // Navigate to HistoryView with Custom range and verify live DatePicker uses custom CalendarStyle
                historyVm.SelectedPreset = HistoryTimePreset.Custom;
                mainVm.SelectedPage = NavPage.History;
                mainWindow.UpdateLayout();
                var historyDatePickers = FindVisualChildren<DatePicker>(mainWindow).ToList();
                Assert.True(historyDatePickers.Count >= 2);
                Assert.All(historyDatePickers, picker => Assert.NotNull(picker.CalendarStyle));
            }
            finally
            {
                mainWindow.AllowRealClose = true;
                mainWindow.Close();
            }

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task DevicesViewModel_SimpleMode_HidesRawSensorIds_AndExposesInAdvanced()
    {
        var dbPath = Path.Combine(_tempDir, "devices_clean_test.db");
        var backupDir = Path.Combine(_tempDir, "devices_clean_backups");
        var pipeName = "WattScope.DevicesClean." + Guid.NewGuid().ToString("N");
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        var snap = new LiveSnapshotDto
        {
            Breakdown = new PowerBreakdown
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                PDcWatts = 80.0,
                PPcAcWatts = 95.0,
                PPsuLossWatts = 15.0,
                PTotalWatts = 110.0,
                PsuEfficiency = 0.84,
                PsuLoadFraction = 0.2,
                OperatingMode = OperatingMode.SoftwareEstimation,
                OverallMeasurementType = MeasurementType.HardwareReported,
                OverallConfidence = ConfidenceInfo.High(),
                ComponentSamples =
                [
                    new TelemetrySample
                    {
                        DeviceId = "cpu0", ComponentId = "cpu0", SensorId = "RAPL_0_PKG", SensorName = "CPU Package (RAPL_0_PKG)",
                        Provider = "IntelRAPL", Category = ComponentCategory.CpuPackage, PowerWatts = 35.0,
                        MeasurementScope = MeasurementScope.CpuPackage, MeasurementType = MeasurementType.HardwareReported,
                        Confidence = ConfidenceInfo.High(), Status = SensorStatus.Ok
                    },
                    new TelemetrySample
                    {
                        DeviceId = "gpu0", ComponentId = "gpu0", SensorId = "NVAPI_0_BOARD", SensorName = "GPU Board (NVAPI_0)",
                        Provider = "Nvapi", Category = ComponentCategory.GpuBoard, PowerWatts = 45.0,
                        MeasurementScope = MeasurementScope.GpuBoard, MeasurementType = MeasurementType.HardwareReported,
                        Confidence = ConfidenceInfo.High(), Status = SensorStatus.Ok
                    }
                ]
            },
            CollectorMode = "UserMode"
        };

        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        await ipcServer.StartAsync((req, _) =>
        {
            if (req.Command == IpcCommands.GetLiveSnapshot)
            {
                return Task.FromResult(new IpcResponse(true, null, JsonSerializer.Serialize(snap, jsonOpts), req.CorrelationId));
            }
            return Task.FromResult(new IpcResponse(false, "Unsupported", null, req.CorrelationId));
        });

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            var calService = new CalibrationService();
            await using var ipc = new IpcPipeClient(pipeName, connectTimeoutMs: 2000);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, false, false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            await store.PollOnceAsync();

            using var devicesVm = new DevicesViewModel(store, ipc, db, calService, theme, loc);
            Assert.False(devicesVm.IsAdvancedMode);
            Assert.Equal("CPU", devicesVm.CoreComponents.First(c => c.Key == "RAPL_0_PKG").Name);
            Assert.Equal("GPU", devicesVm.CoreComponents.First(c => c.Key == "NVAPI_0_BOARD").Name);
            Assert.All(devicesVm.CoreComponents, c =>
            {
                Assert.DoesNotContain("RAPL_0_PKG", c.Name, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("(", c.Name, StringComparison.Ordinal);
                Assert.DoesNotContain("  ", c.Name, StringComparison.Ordinal);
            });
        });
    }

    [Fact]
    public async Task HistoryViewModel_TodayMinuteBuckets_AggregatesFullCalendarDayOnDrilldown()
    {
        var dbPath = Path.Combine(_tempDir, "history_drilldown_test.db");
        var backupDir = Path.Combine(_tempDir, "history_drilldown_backups");
        var pipeName = "WattScope.HistoryDrill." + Guid.NewGuid().ToString("N");
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        var vnTz = EvnReferenceSeeds.GetVietnamTimeZone();
        var todayLocal = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, vnTz).DateTime);
        var baseLocal = todayLocal.ToDateTime(new TimeOnly(8, 0));
        var tStartUtc = new DateTimeOffset(baseLocal, vnTz.GetUtcOffset(baseLocal)).ToUniversalTime();

        var minuteBuckets = new List<RollupBucket>(60);
        for (int i = 0; i < 60; i++)
        {
            double maxW = i == 25 ? 185.0 : 125.0;
            minuteBuckets.Add(new RollupBucket(
                tStartUtc.AddMinutes(i),
                AvgWatts: 120.0,
                MinWatts: 110.0,
                MaxWatts: maxW,
                EnergyWh: 2.0,
                CostVnd: 5.0m,
                TariffVersionId: "evn-2892",
                SampleCount: 60));
        }

        var timelineResult = new TimelineSeriesResult(
            minuteBuckets,
            [new EnergyGapRecord("g-1", tStartUtc.AddMinutes(20), tStartUtc.AddMinutes(21), EnergyGapReason.SleepOrHibernate, false, "Short sleep")],
            TotalEnergyKwh: 0.120,
            AvgWatts: 120.0,
            PeakWatts: 185.0,
            EstimatedCostVnd: 300m);

        await using var ipcServer = new NamedPipeIpcServer(pipeName);
        await ipcServer.StartAsync((req, _) =>
        {
            if (req.Command == IpcCommands.GetRecentTimeline)
            {
                return Task.FromResult(new IpcResponse(true, null, JsonSerializer.Serialize(timelineResult, jsonOpts), req.CorrelationId));
            }
            return Task.FromResult(new IpcResponse(false, "Unsupported", null, req.CorrelationId));
        });

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            await using var ipc = new IpcPipeClient(pipeName, connectTimeoutMs: 2000);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, false, false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            using var historyVm = new HistoryViewModel(store, ipc, db, theme, loc);
            await historyVm.OnActivatedAsync();

            // Today has 60 minute buckets -> drilldown must sum full day (0,120 kWh & 300 đ & Peak 185 W), NOT 1 minute (0 đ)
            Assert.True(historyVm.HasSelectedDay);
            Assert.Equal("0,120 kWh", historyVm.SelectedDayEnergyText);
            Assert.Equal("300 đ", historyVm.SelectedDayCostText);
            Assert.Contains("185,0 W", historyVm.SelectedDayPowerText);
            Assert.Contains("60 phút hoạt động", historyVm.SelectedDayGapCountText);
            Assert.Contains("1 khoảng nghỉ", historyVm.SelectedDayGapCountText);
        });
    }

    [Fact]
    public async Task LocalizationResources_HaveExactOneToOneKeyParity_ViAndEn()
    {
        await RunOnStaAsync(() =>
        {
            var viDict = new ResourceDictionary { Source = new Uri("pack://application:,,,/WattScope;component/Resources/Strings.vi-VN.xaml", UriKind.Absolute) };
            var enDict = new ResourceDictionary { Source = new Uri("pack://application:,,,/WattScope;component/Resources/Strings.en-US.xaml", UriKind.Absolute) };

            var viKeys = viDict.Keys.Cast<object>().Select(k => k.ToString()!).ToHashSet(StringComparer.Ordinal);
            var enKeys = enDict.Keys.Cast<object>().Select(k => k.ToString()!).ToHashSet(StringComparer.Ordinal);

            var missingInEn = viKeys.Except(enKeys).OrderBy(x => x).ToList();
            var missingInVi = enKeys.Except(viKeys).OrderBy(x => x).ToList();

            Assert.True(missingInEn.Count == 0, "Missing in Strings.en-US.xaml: " + string.Join(", ", missingInEn));
            Assert.True(missingInVi.Count == 0, "Missing in Strings.vi-VN.xaml: " + string.Join(", ", missingInVi));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task UiPolish_TariffMetadataSpacing_XmlSpacePreserve_AndUsbPeripheralLocalization()
    {
        var dbPath = Path.Combine(_tempDir, "ui_polish_test.db");
        var backupDir = Path.Combine(_tempDir, "ui_polish_backups");
        var deadPipe = "WattScope.UiPolish." + Guid.NewGuid().ToString("N");

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        await RunOnStaAsync(async () =>
        {
            var viDict = LoadCompiledBamlDictionary("resources/strings.vi-vn.baml");
            var enDict = LoadCompiledBamlDictionary("resources/strings.en-us.baml");

            Assert.Equal("Hiệu lực: ", viDict["Billing.EffectivePrefix"]);
            Assert.Equal(" · VAT: ", viDict["Billing.VatPrefix"]);
            Assert.Equal(" · Nguồn: ", viDict["Billing.SourcePrefix"]);
            Assert.Equal("Chế độ: ", viDict["Settings.DiagModePrefix"]);
            Assert.Equal(" · CSDL: ", viDict["Settings.DiagDbPrefix"]);
            Assert.Equal(" · IPC RTT: ", viDict["Settings.DiagIpcPrefix"]);
            Assert.Equal(" · Toàn vẹn: ", viDict["Settings.DiagIntegrityPrefix"]);

            Assert.Equal("Effective: ", enDict["Billing.EffectivePrefix"]);
            Assert.Equal(" · VAT: ", enDict["Billing.VatPrefix"]);
            Assert.Equal(" · Source: ", enDict["Billing.SourcePrefix"]);
            Assert.Equal("Mode: ", enDict["Settings.DiagModePrefix"]);
            Assert.Equal(" · DB: ", enDict["Settings.DiagDbPrefix"]);
            Assert.Equal(" · IPC RTT: ", enDict["Settings.DiagIpcPrefix"]);
            Assert.Equal(" · Integrity: ", enDict["Settings.DiagIntegrityPrefix"]);

            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            var forecaster = new EnergyForecasterAndSimulator(billingEngine);
            using var tariffUpdater = new EvnTariffUpdater(new TariffUpdaterOptions { OfficialUrls = Array.Empty<string>() });
            await using var ipc = new IpcPipeClient(deadPipe, connectTimeoutMs: 100);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, false, false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            using var billingVm = new BillingPageViewModel(store, ipc, db, analytics, billingEngine, forecaster, tariffUpdater, loc);
            await billingVm.OnActivatedAsync();

            Assert.Equal(
                $"Hiệu lực: {billingVm.EffectiveFromText} · VAT: {billingVm.VatRateText} · Nguồn: {billingVm.SourceDomainText}",
                billingVm.TariffMetadataText);
            Assert.Contains("Hiệu lực: ", billingVm.TariffMetadataText, StringComparison.Ordinal);
            Assert.Contains(" · VAT: ", billingVm.TariffMetadataText, StringComparison.Ordinal);
            Assert.Contains(" · Nguồn: ", billingVm.TariffMetadataText, StringComparison.Ordinal);

            loc.SetLanguage("en-US");
            Assert.Equal(
                $"Effective: {billingVm.EffectiveFromText} · VAT: {billingVm.VatRateText} · Source: {billingVm.SourceDomainText}",
                billingVm.TariffMetadataText);
            Assert.Contains("Effective: ", billingVm.TariffMetadataText, StringComparison.Ordinal);
            Assert.Contains(" · VAT: ", billingVm.TariffMetadataText, StringComparison.Ordinal);
            Assert.Contains(" · Source: ", billingVm.TariffMetadataText, StringComparison.Ordinal);

            Assert.Equal(
                "Thiết bị USB/HID dùng nguồn PC",
                DevicesViewModel.CleanSensorDisplayName("PSU-Powered USB/HID Peripherals (4 devices)", ComponentCategory.PeripheralInternal, isAdvancedMode: false, vi: true));
            Assert.Equal(
                "PSU-Powered USB/HID Peripherals",
                DevicesViewModel.CleanSensorDisplayName("PSU-Powered USB/HID Peripherals (4 devices)", ComponentCategory.PeripheralInternal, isAdvancedMode: false, vi: false));
            Assert.Equal(
                "PSU-Powered USB/HID Peripherals (4 devices)",
                DevicesViewModel.CleanSensorDisplayName("PSU-Powered USB/HID Peripherals (4 devices)", ComponentCategory.PeripheralInternal, isAdvancedMode: true, vi: true));
            Assert.Equal(
                "Thiết bị ngoại vi",
                DevicesViewModel.CleanSensorDisplayName(string.Empty, ComponentCategory.PeripheralInternal, isAdvancedMode: false, vi: true));
            Assert.Equal(
                "Peripherals",
                DevicesViewModel.CleanSensorDisplayName(string.Empty, ComponentCategory.PeripheralInternal, isAdvancedMode: false, vi: false));
        });
    }

    [Fact]
    public async Task BillingPageViewModel_TariffSyncWithAppStateStore_SurvivesLanguageToggleAndUpdatesSimulator()
    {
        var dbPath = Path.Combine(_tempDir, "tariff_sync_test.db");
        var backupDir = Path.Combine(_tempDir, "tariff_sync_backups");
        var deadPipe = "WattScope.TariffSync." + Guid.NewGuid().ToString("N");
        var manifestPath = Path.Combine(_tempDir, "custom_tariff.json");

        await using var db = new SqliteTelemetryDatabase(dbPath, backupDir);
        await db.InitializeAsync();

        var customTiers = new List<TariffTier>
        {
            new(1, 0m, 100m, 2500m),
            new(2, 100m, 200m, 2800m),
            new(3, 200m, 400m, 3200m),
            new(4, 400m, 700m, 3600m),
            new(5, 700m, null, 4000m)
        };
        var expectedSha = TariffScheduleValidator.ComputeCanonicalSha256("evn-custom-2027", customTiers, 2900m, 0.08m);
        var customSchedule = new TariffSchedule
        {
            VersionId = "evn-custom-2027",
            SourceKind = TariffSourceKind.UserCustomManifest,
            VerifiedFromOfficialWeb = true,
            EffectiveFromUtc = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
            VatRate = 0.08m,
            Tiers = customTiers,
            AverageReferenceRateVnd = 2900m,
            SourceUrl = "https://cskh.evnspc.vn/TraCuu/ThongTinGiaDien",
            ContentSha256 = expectedSha,
            FetchedUtc = DateTimeOffset.UtcNow,
            DecisionTitle = "Quyết định 9999/QĐ-BCT"
        };
        var envelopeJson = JsonSerializer.Serialize(
            new TariffManifestEnvelope(customSchedule, expectedSha),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });
        await File.WriteAllTextAsync(manifestPath, envelopeJson);

        await RunOnStaAsync(async () =>
        {
            var billingEngine = new VietnamBillingEngine();
            var analytics = new AnalyticsQueryService(db, billingEngine);
            var forecaster = new EnergyForecasterAndSimulator(billingEngine);
            using var tariffUpdater = new EvnTariffUpdater(new TariffUpdaterOptions { OfficialUrls = Array.Empty<string>() });
            await using var ipc = new IpcPipeClient(deadPipe, connectTimeoutMs: 100);
            var toastSink = new InAppToastSink();
            var notifications = new NotificationService([toastSink]);
            using var theme = new ThemeService();
            var loc = new LocalizationService();
            loc.SetLanguage("vi-VN");
            theme.Initialize(ThemePreference.Dark, false, false);
            var gameDetector = new FullscreenGameDetector();
            using var hostLauncher = new BackgroundHostLauncher();

            using var store = new AppStateStore(ipc, db, analytics, notifications, toastSink, theme, loc, gameDetector, hostLauncher);
            using var billingVm = new BillingPageViewModel(store, ipc, db, analytics, billingEngine, forecaster, tariffUpdater, loc);
            await billingVm.OnActivatedAsync();

            var seedMarginalRate = billingVm.SimMarginalRateText;
            Assert.Equal(EvnReferenceSeeds.Decision2892VersionId, store.ActiveTariff.VersionId);

            // Import custom manifest -> must sync store.ActiveTariff, metadata, badge, and simulator
            await billingVm.ImportLocalManifestFromPathAsync(manifestPath);

            Assert.Equal("evn-custom-2027", store.ActiveTariff.VersionId);
            Assert.Equal("Quyết định 9999/QĐ-BCT", billingVm.DecisionTitle);
            Assert.Equal("Đã xác minh từ nguồn chính thức", billingVm.VerificationBadgeText);
            Assert.Contains("01/01/2027", billingVm.TariffMetadataText, StringComparison.Ordinal);
            Assert.NotEqual(seedMarginalRate, billingVm.SimMarginalRateText);
            Assert.Equal("2.700 đ/kWh", billingVm.SimMarginalRateText);

            // Toggle vi-VN -> en-US -> vi-VN: updated tariff must NOT revert to stale seed
            loc.SetLanguage("en-US");
            Assert.Equal("Quyết định 9999/QĐ-BCT", billingVm.DecisionTitle);
            Assert.Equal("Verified from Official Source", billingVm.VerificationBadgeText);
            Assert.StartsWith("Effective: ", billingVm.TariffMetadataText, StringComparison.Ordinal);
            Assert.Equal("2,700 đ/kWh", billingVm.SimMarginalRateText);

            loc.SetLanguage("vi-VN");
            Assert.Equal("Quyết định 9999/QĐ-BCT", billingVm.DecisionTitle);
            Assert.Equal("Đã xác minh từ nguồn chính thức", billingVm.VerificationBadgeText);
            Assert.StartsWith("Hiệu lực: ", billingVm.TariffMetadataText, StringComparison.Ordinal);
            Assert.Equal("2.700 đ/kWh", billingVm.SimMarginalRateText);

            // Direct UpdateActiveTariff also raises SnapshotUpdated
            bool snapshotUpdatedFired = false;
            store.SnapshotUpdated += (_, _) => snapshotUpdatedFired = true;
            var secondSchedule = customSchedule with { VersionId = "evn-custom-2028", DecisionTitle = "Quyết định 8888/QĐ-BCT" };
            store.UpdateActiveTariff(secondSchedule);
            await FlushDispatcherAsync();
            Assert.Equal("evn-custom-2028", store.ActiveTariff.VersionId);
            Assert.True(snapshotUpdatedFired);
        });
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }
            foreach (var nested in FindVisualChildren<T>(child))
            {
                yield return nested;
            }
        }
    }
}
