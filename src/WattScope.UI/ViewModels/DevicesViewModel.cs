using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Analytics;
using WattScope.Core.Enums;
using WattScope.Core.Formatting;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.PowerEstimator;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class DeviceCardItem : ObservableObject
{
    public string Key { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string CategoryLabel { get; init; } = string.Empty;
    public string WattsText { get; init; } = "— W";
    public string ProvenanceText { get; init; } = string.Empty;
    public MeasurementType MeasurementType { get; init; }
    public string DetailSummary { get; init; } = string.Empty;
    public string AdvancedDetail { get; init; } = string.Empty;

    [ObservableProperty]
    private bool _isExpanded;

    [RelayCommand]
    private void ToggleExpand() => IsExpanded = !IsExpanded;
}

public sealed partial class AppGroupRow : ObservableObject
{
    public string AppName { get; init; } = string.Empty;
    public int ProcessCount { get; init; }
    public string ProcessCountBadge => ProcessCount > 1 ? $"({ProcessCount})" : string.Empty;
    public double AttributedWatts { get; init; }
    public string WattsText { get; init; } = string.Empty;
    public string EnergyWhText { get; init; } = string.Empty;
    public string CpuText { get; init; } = string.Empty;
    public string GpuText { get; init; } = string.Empty;
    public string MemoryText { get; init; } = string.Empty;
    public IReadOnlyList<AppEnergySample> ChildProcesses { get; init; } = Array.Empty<AppEnergySample>();

    [ObservableProperty]
    private bool _isExpanded;

    [RelayCommand]
    private void ToggleExpand() => IsExpanded = !IsExpanded;
}

public sealed partial class DevicesViewModel : ObservableObject, IPageActivatable, IDisposable
{
    private static readonly Dictionary<string, string> KnownAppAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "Google Chrome",
        ["msedge"] = "Microsoft Edge",
        ["firefox"] = "Mozilla Firefox",
        ["brave"] = "Brave Browser",
        ["code"] = "Visual Studio Code",
        ["devenv"] = "Visual Studio",
        ["discord"] = "Discord",
        ["steam"] = "Steam",
        ["steamwebhelper"] = "Steam",
        ["explorer"] = "Windows Explorer",
        ["wattscope"] = "WattScope",
        ["wattscope.backgroundservice"] = "WattScope Background",
        ["svchost"] = "Windows Services",
        ["nvidia web helper"] = "NVIDIA App"
    };

    private readonly AppStateStore _store;
    private readonly IpcPipeClient _ipc;
    private readonly ITelemetryDatabase _database;
    private readonly ICalibrationService _calibrationService;
    private readonly ThemeService _theme;
    private readonly LocalizationService _localization;
    private AppEnergyProfiler? _offlineFallbackProfiler;
    private bool _disposed;

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private bool _isDarkTheme = true;

    // Power Flow summary
    [ObservableProperty]
    private string _pDcText = "— W";

    [ObservableProperty]
    private string _pPsuLossText = "— W";

    [ObservableProperty]
    private string _pPcAcText = "— W";

    [ObservableProperty]
    private string _pMonitorsExternalText = "— W";

    [ObservableProperty]
    private string _pTotalText = "— W";

    [ObservableProperty]
    private string _psuModelName = string.Empty;

    [ObservableProperty]
    private string _psuEfficiencyText = "— %";

    [ObservableProperty]
    private string _psuLoadText = "— %";

    [ObservableProperty]
    private bool _isPsuCalibrated;

    [ObservableProperty]
    private string _psuCalibrationBadgeText = "Chưa hiệu chỉnh";

    [ObservableProperty]
    private bool _isPsuExpanded;

    [ObservableProperty]
    private IReadOnlyList<PsuCurvePoint> _psuCurvePoints = Array.Empty<PsuCurvePoint>();

    [ObservableProperty]
    private double _psuLoadFraction;

    [ObservableProperty]
    private double _psuEfficiencyFraction;

    // Monitors / External CRUD
    [ObservableProperty]
    private string _newMonitorId = string.Empty;

    [ObservableProperty]
    private string _newMonitorName = string.Empty;

    [ObservableProperty]
    private double _newMonitorMinWatts = 12.0;

    [ObservableProperty]
    private double _newMonitorMaxWatts = 32.0;

    [ObservableProperty]
    private double _newMonitorStandbyWatts = 0.5;

    [ObservableProperty]
    private bool _newMonitorUseDdcCi = true;

    [ObservableProperty]
    private string _newExternalName = string.Empty;

    [ObservableProperty]
    private double _newExternalWatts = 10.0;

    [ObservableProperty]
    private string _newExternalCategory = "External";

    [ObservableProperty]
    private bool _newExternalAlwaysOn;

    [ObservableProperty]
    private string _crudStatusMessage = string.Empty;

    // Applications grouped view
    [ObservableProperty]
    private int _selectedAppWindowIndex; // 0=Live, 1=1h, 2=24h, 3=7d

    [ObservableProperty]
    private double _totalPcAcWatts;

    [ObservableProperty]
    private double _appsSumWatts;

    [ObservableProperty]
    private double _systemBackgroundWatts;

    [ObservableProperty]
    private double _unallocatedWatts;

    [ObservableProperty]
    private string _appsSummaryLine = string.Empty;

    [ObservableProperty]
    private string _systemBackgroundText = "0,0 W";

    [ObservableProperty]
    private string _unallocatedText = "0,0 W";

    public ObservableCollection<DeviceCardItem> CoreComponents { get; } = [];
    public ObservableCollection<DeviceCardItem> MonitorCards { get; } = [];
    public ObservableCollection<MonitorConfig> ConfiguredMonitors { get; } = [];
    public ObservableCollection<ExternalDeviceConfig> ConfiguredExternalDevices { get; } = [];
    public ObservableCollection<AppGroupRow> AppGroups { get; } = [];
    public ObservableCollection<string> DeduplicationNotes { get; } = [];
    public ObservableCollection<string> ExcludedSensorIds { get; } = [];

    public DevicesViewModel(
        AppStateStore store,
        IpcPipeClient ipc,
        ITelemetryDatabase database,
        ICalibrationService calibrationService,
        ThemeService theme,
        LocalizationService localization)
    {
        _store = store;
        _ipc = ipc;
        _database = database;
        _calibrationService = calibrationService;
        _theme = theme;
        _localization = localization;

        IsAdvancedMode = _store.Settings.IsAdvancedMode;
        IsDarkTheme = _theme.IsDarkActive;

        _store.SnapshotUpdated += OnSnapshotUpdated;
        _store.SettingsUpdated += OnSettingsUpdated;
        _theme.ThemeOrMotionChanged += OnThemeChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        LoadConfigs();
        RefreshLiveState();
    }

    private void OnSnapshotUpdated(object? sender, EventArgs e)
    {
        RefreshLiveState();
        if (SelectedAppWindowIndex == 0)
        {
            _ = RefreshAppsAsync();
        }
    }

    private void OnSettingsUpdated(object? sender, EventArgs e)
    {
        IsAdvancedMode = _store.Settings.IsAdvancedMode;
        LoadConfigs();
        RefreshLiveState();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        IsDarkTheme = _theme.IsDarkActive;
        RefreshLiveState();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        RefreshLiveState();
        _ = RefreshAppsAsync();
    }

    public async Task OnActivatedAsync()
    {
        LoadConfigs();
        RefreshLiveState();
        await RefreshAppsAsync();
    }

    partial void OnSelectedAppWindowIndexChanged(int value) => _ = RefreshAppsAsync();

    [RelayCommand]
    private void TogglePsuExpand() => IsPsuExpanded = !IsPsuExpanded;

    [RelayCommand]
    private void SelectAppWindow(string? indexText)
    {
        if (int.TryParse(indexText, out int idx))
        {
            SelectedAppWindowIndex = Math.Clamp(idx, 0, 3);
        }
    }

    private void LoadConfigs()
    {
        ConfiguredMonitors.Clear();
        foreach (var m in _store.Settings.PowerModel.Monitors)
        {
            ConfiguredMonitors.Add(m);
        }

        ConfiguredExternalDevices.Clear();
        foreach (var d in _store.Settings.PowerModel.ExternalDevices)
        {
            ConfiguredExternalDevices.Add(d);
        }

        var psu = _store.Settings.PowerModel.Psu;
        var calProfile = _calibrationService.GetActiveProfile();
        PsuModelName = psu.ModelName;
        IsPsuCalibrated = calProfile.IsCalibrated || psu.IsUserConfigured;
        PsuCalibrationBadgeText = calProfile.IsCalibrated
            ? (_localization.IsVietnamese ? $"Đã hiệu chỉnh ({calProfile.SampleCount} mẫu)" : $"Calibrated ({calProfile.SampleCount} samples)")
            : _localization.Get("Common.Uncalibrated");
        PsuCurvePoints = PsuEfficiencyModel.GetCurvePoints(psu, calProfile);
    }

    private void RefreshLiveState()
    {
        var lang = _localization.CurrentLanguage;
        bool vi = _localization.IsVietnamese;
        var snap = _store.CurrentSnapshot;

        if (snap is null)
        {
            PDcText = "— W";
            PPsuLossText = "— W";
            PPcAcText = "— W";
            PMonitorsExternalText = "— W";
            PTotalText = "— W";
            return;
        }

        var b = snap.Breakdown;
        PDcText = WattScopeFormatter.FormatWatts(b.PDcWatts, lang);
        PPsuLossText = WattScopeFormatter.FormatWatts(b.PPsuLossWatts, lang);
        PPcAcText = WattScopeFormatter.FormatWatts(b.PPcAcWatts, lang);
        PMonitorsExternalText = WattScopeFormatter.FormatWatts(b.PMonitorsWatts + b.PExternalWatts, lang);
        PTotalText = WattScopeFormatter.FormatWatts(b.PTotalWatts, lang);

        PsuLoadFraction = b.PsuLoadFraction;
        PsuEfficiencyFraction = b.PsuEfficiency;
        PsuEfficiencyText = $"{b.PsuEfficiency * 100.0:F1}%";
        PsuLoadText = $"{b.PsuLoadFraction * 100.0:F1}%";

        var excluded = new HashSet<string>(b.ExcludedSensorIds, StringComparer.OrdinalIgnoreCase);

        // Core components (preserve expansion state across 1s updates)
        var coreExpanded = CoreComponents.Where(c => c.IsExpanded).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        CoreComponents.Clear();

        foreach (var s in b.ComponentSamples
            .Where(x => !excluded.Contains(x.SensorId) && x.Category is not (ComponentCategory.Monitor or ComponentCategory.ExternalDevice or ComponentCategory.SmartMeter or ComponentCategory.Ups or ComponentCategory.Psu))
            .OrderByDescending(x => x.PowerWatts ?? -1))
        {
            var temp = s.ExtraMetrics is not null && s.ExtraMetrics.TryGetValue("temperature_c", out var tc)
                ? $"{tc:F0} °C"
                : (vi ? "Không có cảm biến nhiệt" : "No temp sensor");
            var clk = s.ExtraMetrics is not null && s.ExtraMetrics.TryGetValue("core_clock_mhz", out var mhz)
                ? $" · {mhz:F0} MHz"
                : string.Empty;

            CoreComponents.Add(new DeviceCardItem
            {
                Key = s.SensorId,
                Name = CleanSensorDisplayName(s.SensorName, s.Category, IsAdvancedMode, vi),
                CategoryLabel = LocalizeCategory(s.Category, vi),
                WattsText = s.PowerWatts.HasValue ? WattScopeFormatter.FormatWatts(s.PowerWatts.Value, lang) : "— W",
                ProvenanceText = WattScopeFormatter.LocalizeMeasurementType(s.MeasurementType, lang),
                MeasurementType = s.MeasurementType,
                DetailSummary = $"{temp}{clk} · {(vi ? "Độ tin cậy" : "Confidence")} {s.Confidence.Score * 100:F0}%",
                AdvancedDetail = $"{s.Provider} | {s.SensorId} | {s.Status} | {s.DiagnosticDetail ?? "OK"}",
                IsExpanded = coreExpanded.Contains(s.SensorId)
            });
        }

        // Monitor cards
        var monExpanded = MonitorCards.Where(c => c.IsExpanded).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        MonitorCards.Clear();
        foreach (var s in b.ComponentSamples.Where(x => x.Category == ComponentCategory.Monitor))
        {
            string brightness = s.ExtraMetrics is not null && s.ExtraMetrics.TryGetValue("brightness_pct", out var br)
                ? $"{br:F0}%"
                : (vi ? "Không đọc được DDC/CI" : "DDC/CI N/A");
            string activeState = s.ExtraMetrics is not null && s.ExtraMetrics.TryGetValue("screen_on", out var on) && on <= 0.5
                ? (vi ? "Chờ / Tắt màn" : "Standby")
                : (vi ? "Đang bật" : "Active");

            MonitorCards.Add(new DeviceCardItem
            {
                Key = s.SensorId,
                Name = CleanMonitorDisplayName(s.SensorName, IsAdvancedMode),
                CategoryLabel = activeState,
                WattsText = s.PowerWatts.HasValue ? WattScopeFormatter.FormatWatts(s.PowerWatts.Value, lang) : "— W",
                ProvenanceText = WattScopeFormatter.LocalizeMeasurementType(s.MeasurementType, lang),
                MeasurementType = s.MeasurementType,
                DetailSummary = vi ? $"Độ sáng: {brightness} · Trạng thái: {activeState}" : $"Brightness: {brightness} · State: {activeState}",
                AdvancedDetail = $"{s.Provider} | {s.SensorId} | {s.DiagnosticDetail ?? "OK"}",
                IsExpanded = monExpanded.Contains(s.SensorId)
            });
        }

        DeduplicationNotes.Clear();
        foreach (var note in b.DeduplicationNotes)
        {
            DeduplicationNotes.Add(note);
        }

        ExcludedSensorIds.Clear();
        foreach (var ex in b.ExcludedSensorIds)
        {
            ExcludedSensorIds.Add(ex);
        }
    }

    [RelayCommand]
    public async Task RefreshAppsAsync()
    {
        var snap = _store.CurrentSnapshot;
        var lang = _localization.CurrentLanguage;
        bool vi = _localization.IsVietnamese;

        if (SelectedAppWindowIndex == 0)
        {
            if (snap is null)
            {
                AppGroups.Clear();
                return;
            }

            IReadOnlyList<AppEnergySample> rawApps = snap.TopApps;
            double totalAc = Math.Max(0.0, snap.Breakdown.PPcAcWatts);
            double sysBg = snap.SystemBackgroundWatts;
            double unalloc = snap.UnallocatedWatts;

            if (rawApps.Count == 0 && _store.IsConnected)
            {
                try
                {
                    var now = DateTimeOffset.UtcNow;
                    rawApps = await _ipc.GetAppEnergyAsync(now.AddMinutes(-2), now);
                }
                catch
                {
                }
            }

            // Only invoke local profiler if completely disconnected from BackgroundService (offline standalone)
            if (rawApps.Count == 0 && !_store.IsConnected)
            {
                _offlineFallbackProfiler ??= new AppEnergyProfiler(new WindowsProcessMetricsSource());
                var localRes = await _offlineFallbackProfiler.SampleProcessesAsync(snap.Breakdown, TimeSpan.FromSeconds(1));
                rawApps = localRes.Apps;
                totalAc = localRes.TotalPcAcWatts;
                sysBg = localRes.SystemBackgroundWatts;
                unalloc = localRes.UnallocatedWatts;
            }

            double appsSum = rawApps.Sum(a => Math.Max(0.0, a.AttributedWatts));
            if (sysBg <= 0.0 && unalloc <= 0.0 && totalAc > appsSum)
            {
                unalloc = Math.Max(0.0, totalAc - appsSum);
            }

            ApplyAppGrouping(rawApps, totalAc, appsSum, sysBg, unalloc, lang, vi);
            return;
        }

        // Historical window (1=1h, 2=24h, 3=7d)
        var nowUtc = DateTimeOffset.UtcNow;
        var from = SelectedAppWindowIndex switch
        {
            1 => nowUtc.AddHours(-1),
            2 => nowUtc.AddHours(-24),
            _ => nowUtc.AddDays(-7)
        };

        IReadOnlyList<AppEnergySample> items;
        try
        {
            items = await _ipc.GetAppEnergyAsync(from, nowUtc);
        }
        catch
        {
            items = await _database.GetTopAppsAsync(from, nowUtc, 50);
        }
        if (items.Count == 0)
        {
            items = await _database.GetTopAppsAsync(from, nowUtc, 50);
        }

        var resolution = SelectedAppWindowIndex == 3 ? TimelineResolution.Hour : TimelineResolution.Minute;
        var query = new TimelineQuery(from, nowUtc, resolution, 2000);
        TimelineSeriesResult? timeline = null;
        try
        {
            timeline = await _ipc.GetRecentTimelineAsync(query);
        }
        catch
        {
        }
        timeline ??= await _database.GetTimelineAsync(query);

        double appsHistSum = items.Sum(a => Math.Max(0.0, a.AttributedWatts));
        double monAndExt = snap is not null ? snap.Breakdown.PMonitorsWatts + snap.Breakdown.PExternalWatts : 0.0;
        double totalHistPcAc = timeline.Buckets.Count > 0
            ? Math.Max(appsHistSum, timeline.AvgWatts - monAndExt)
            : Math.Max(appsHistSum, snap?.Breakdown.PPcAcWatts ?? appsHistSum);
        double residual = Math.Max(0.0, totalHistPcAc - appsHistSum);
        double sysShare = snap is not null && (snap.SystemBackgroundWatts + snap.UnallocatedWatts) > 1e-6
            ? Math.Clamp(snap.SystemBackgroundWatts / (snap.SystemBackgroundWatts + snap.UnallocatedWatts), 0.0, 1.0)
            : 0.25;
        double histSys = residual * sysShare;
        double histUnalloc = Math.Max(0.0, totalHistPcAc - appsHistSum - histSys);

        ApplyAppGrouping(items, totalHistPcAc, appsHistSum, histSys, histUnalloc, lang, vi);
    }

    private void ApplyAppGrouping(
        IReadOnlyList<AppEnergySample> samples,
        double totalAc,
        double appsSum,
        double sysBg,
        double unalloc,
        string lang,
        bool vi)
    {
        var expandedNames = AppGroups.Where(g => g.IsExpanded).Select(g => g.AppName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var grouped = samples
            .GroupBy(s => NormalizeApplicationName(s.ProcessName), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var children = g.OrderByDescending(x => x.AttributedWatts).ToList();
                var sumW = children.Sum(x => Math.Max(0.0, x.AttributedWatts));
                var sumWh = children.Sum(x => Math.Max(0.0, x.EnergyWh));
                var sumCpu = Math.Min(100.0, children.Sum(x => Math.Max(0.0, x.CpuPercent)));
                var sumGpu = Math.Min(100.0, children.Max(x => Math.Max(0.0, x.GpuPercent)));
                var sumMem = children.Sum(x => Math.Max(0.0, x.MemoryMb));

                return new AppGroupRow
                {
                    AppName = g.Key,
                    ProcessCount = children.Count,
                    AttributedWatts = sumW,
                    WattsText = WattScopeFormatter.FormatWatts(sumW, lang),
                    EnergyWhText = $"{sumWh.ToString("N1", WattScopeFormatter.ResolveCulture(lang))} Wh",
                    CpuText = $"{sumCpu.ToString("N1", WattScopeFormatter.ResolveCulture(lang))}%",
                    GpuText = $"{sumGpu.ToString("N1", WattScopeFormatter.ResolveCulture(lang))}%",
                    MemoryText = $"{sumMem.ToString("N0", WattScopeFormatter.ResolveCulture(lang))} MB",
                    ChildProcesses = children,
                    IsExpanded = expandedNames.Contains(g.Key)
                };
            })
            .OrderByDescending(g => g.AttributedWatts)
            .Take(30)
            .ToList();

        AppGroups.Clear();
        foreach (var row in grouped)
        {
            AppGroups.Add(row);
        }

        TotalPcAcWatts = Math.Round(totalAc, 2);
        AppsSumWatts = Math.Round(appsSum, 2);
        SystemBackgroundWatts = Math.Round(sysBg, 2);
        UnallocatedWatts = Math.Round(unalloc, 2);
        SystemBackgroundText = WattScopeFormatter.FormatWatts(sysBg, lang);
        UnallocatedText = WattScopeFormatter.FormatWatts(unalloc, lang);
        AppsSummaryLine = vi
            ? $"Ứng dụng: {WattScopeFormatter.FormatWatts(appsSum, lang)}  ·  Hệ thống & Nền: {SystemBackgroundText}  ·  Chưa phân bổ: {UnallocatedText}"
            : $"Apps: {WattScopeFormatter.FormatWatts(appsSum, lang)}  ·  System & Background: {SystemBackgroundText}  ·  Unallocated: {UnallocatedText}";
    }

    public static string NormalizeApplicationName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return "Unknown";
        }

        var trimmed = processName.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        if (KnownAppAliases.TryGetValue(trimmed, out var friendly))
        {
            return friendly;
        }

        return char.ToUpperInvariant(trimmed[0]) + trimmed[1..];
    }

    public static string CleanSensorDisplayName(string name, ComponentCategory category, bool isAdvancedMode, bool vi = true)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return LocalizeCategory(category, vi);
        }

        string cleaned = name;
        if (!isAdvancedMode)
        {
            // Strip raw sensor/provider tokens in parentheses such as (RAPL_0_PKG), (NVAPI_0), (D3DKMT_...)
            cleaned = Regex.Replace(cleaned, @"\s*\([^)]*\)", string.Empty);
            cleaned = Regex.Replace(cleaned, @"\b(?:RAPL|NVAPI|ADL|D3DKMT|LHM|OHM)_[A-Z0-9_]+\b", string.Empty, RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"\b(?:Package|Board)\b", string.Empty, RegexOptions.IgnoreCase);
        }

        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
        if (!isAdvancedMode && vi && string.Equals(cleaned, "PSU-Powered USB/HID Peripherals", StringComparison.OrdinalIgnoreCase))
        {
            return "Thiết bị USB/HID dùng nguồn PC";
        }
        return string.IsNullOrWhiteSpace(cleaned) ? LocalizeCategory(category, vi) : cleaned;
    }

    private static string CleanMonitorDisplayName(string name, bool isAdvancedMode)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Monitor";
        }
        string cleaned = isAdvancedMode
            ? name
            : Regex.Replace(name, @"\s*\((?:DISPLAY|RAPL|NVAPI|OHM|LHM|ADL|D3DKMT)[^)]*\)", string.Empty, RegexOptions.IgnoreCase);
        return Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
    }

    private static string LocalizeCategory(ComponentCategory cat, bool vi) => cat switch
    {
        ComponentCategory.CpuPackage or ComponentCategory.CpuCore or ComponentCategory.CpuUncore => vi ? "Bộ xử lý (CPU)" : "Processor (CPU)",
        ComponentCategory.GpuBoard or ComponentCategory.GpuCore or ComponentCategory.GpuVram => vi ? "Card đồ họa (GPU)" : "Graphics (GPU)",
        ComponentCategory.Ram => "RAM",
        ComponentCategory.StorageNvme or ComponentCategory.StorageSataSsd or ComponentCategory.StorageHdd => vi ? "Ổ lưu trữ" : "Storage",
        ComponentCategory.CoolingFan or ComponentCategory.CoolingPump => vi ? "Tản nhiệt / Quạt" : "Cooling",
        ComponentCategory.Motherboard or ComponentCategory.Vrm => vi ? "Bo mạch chủ" : "Motherboard",
        ComponentCategory.PeripheralInternal or ComponentCategory.PeripheralExternal => vi ? "Thiết bị ngoại vi" : "Peripherals",
        _ => vi ? "Linh kiện" : "Component"
    };

    [RelayCommand]
    private async Task AddOrUpdateMonitorAsync()
    {
        if (string.IsNullOrWhiteSpace(NewMonitorName))
        {
            CrudStatusMessage = _localization.IsVietnamese ? "Vui lòng nhập tên màn hình." : "Monitor name is required.";
            return;
        }

        var id = string.IsNullOrWhiteSpace(NewMonitorId)
            ? $"mon-{Guid.NewGuid():N}"[..12]
            : NewMonitorId.Trim();

        var list = ConfiguredMonitors.Where(m => !string.Equals(m.MonitorId, id, StringComparison.OrdinalIgnoreCase)).ToList();
        list.Add(new MonitorConfig
        {
            MonitorId = id,
            Name = NewMonitorName.Trim(),
            MinWatts = Math.Max(0, NewMonitorMinWatts),
            MaxWatts = Math.Max(NewMonitorMinWatts, NewMonitorMaxWatts),
            StandbyWatts = Math.Max(0, NewMonitorStandbyWatts),
            UseDdcCi = NewMonitorUseDdcCi,
            IsUserCalibrated = true
        });

        await _store.SaveAndReloadSettingsAsync(_store.Settings with
        {
            PowerModel = _store.Settings.PowerModel with { Monitors = list }
        });

        NewMonitorId = string.Empty;
        NewMonitorName = string.Empty;
        CrudStatusMessage = _localization.IsVietnamese ? "Đã lưu cấu hình màn hình." : "Monitor configuration saved.";
    }

    [RelayCommand]
    private async Task DeleteMonitorAsync(MonitorConfig? item)
    {
        if (item is null)
        {
            return;
        }

        var list = ConfiguredMonitors.Where(m => m.MonitorId != item.MonitorId).ToList();
        await _store.SaveAndReloadSettingsAsync(_store.Settings with
        {
            PowerModel = _store.Settings.PowerModel with { Monitors = list }
        });
        CrudStatusMessage = _localization.IsVietnamese ? $"Đã xóa màn hình '{item.Name}'." : $"Removed monitor '{item.Name}'.";
    }

    [RelayCommand]
    private async Task AddExternalDeviceAsync()
    {
        if (string.IsNullOrWhiteSpace(NewExternalName))
        {
            CrudStatusMessage = _localization.IsVietnamese ? "Vui lòng nhập tên thiết bị." : "Device name is required.";
            return;
        }

        var list = ConfiguredExternalDevices.ToList();
        list.Add(new ExternalDeviceConfig
        {
            DeviceId = $"ext-{Guid.NewGuid():N}"[..12],
            Name = NewExternalName.Trim(),
            Watts = Math.Max(0, NewExternalWatts),
            IsAlwaysOn = NewExternalAlwaysOn,
            Enabled = true,
            CategoryLabel = string.IsNullOrWhiteSpace(NewExternalCategory) ? "External" : NewExternalCategory.Trim()
        });

        await _store.SaveAndReloadSettingsAsync(_store.Settings with
        {
            PowerModel = _store.Settings.PowerModel with { ExternalDevices = list }
        });

        NewExternalName = string.Empty;
        CrudStatusMessage = _localization.IsVietnamese ? "Đã thêm thiết bị ngoài." : "External device added.";
    }

    [RelayCommand]
    private async Task DeleteExternalDeviceAsync(ExternalDeviceConfig? item)
    {
        if (item is null)
        {
            return;
        }

        var list = ConfiguredExternalDevices.Where(d => d.DeviceId != item.DeviceId).ToList();
        await _store.SaveAndReloadSettingsAsync(_store.Settings with
        {
            PowerModel = _store.Settings.PowerModel with { ExternalDevices = list }
        });
        CrudStatusMessage = _localization.IsVietnamese ? $"Đã xóa '{item.Name}'." : $"Removed '{item.Name}'.";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _store.SnapshotUpdated -= OnSnapshotUpdated;
        _store.SettingsUpdated -= OnSettingsUpdated;
        _theme.ThemeOrMotionChanged -= OnThemeChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
    }
}
