using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Analytics;
using WattScope.BillingEngine;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Formatting;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed record PowerAllocationItem(
    string Label,
    string WattsText,
    double SharePercent,
    string ProvenanceText,
    string AccentKind);

public sealed record OverviewInsightItem(
    string Id,
    string Title,
    string Description,
    string SavingsText,
    AlertSeverity Severity);

public sealed partial class OverviewViewModel : ObservableObject, IPageActivatable, IDisposable
{
    private readonly AppStateStore _store;
    private readonly ThemeService _theme;
    private readonly LocalizationService _localization;
    private readonly ITelemetryDatabase _database;
    private readonly IpcPipeClient _ipc;
    private readonly AnalyticsQueryService _analytics;
    private readonly EnergyForecasterAndSimulator _forecaster;
    private readonly SmartInsightsAdvisor _advisor;
    private bool _disposed;
    private DateTimeOffset _lastInsightFetchUtc = DateTimeOffset.MinValue;

    [ObservableProperty]
    private string _pTotalText = "— W";

    [ObservableProperty]
    private string _provenanceText = "Chưa xác định";

    [ObservableProperty]
    private MeasurementType _overallMeasurementType = MeasurementType.Unavailable;

    [ObservableProperty]
    private string _hourlyBurnText = "0 đ/giờ";

    [ObservableProperty]
    private string _powerStateText = "Chưa xác định";

    [ObservableProperty]
    private string _activeEvnTierText = "Bậc 1";

    [ObservableProperty]
    private string _todayEnergyText = "0,000 kWh";

    [ObservableProperty]
    private string _todayCostText = "0 đ";

    [ObservableProperty]
    private string _monthEnergyText = "0,000 kWh";

    [ObservableProperty]
    private string _monthCostText = "0 đ";

    [ObservableProperty]
    private string _monthEndForecastMainText = "Đang thu thập dữ liệu.";

    [ObservableProperty]
    private string _monthEndForecastDetailText = string.Empty;

    [ObservableProperty]
    private bool _hasSufficientForecastData;

    [ObservableProperty]
    private int _selectedChartRange; // 0=Live, 1=Today, 2=7d, 3=Month

    [ObservableProperty]
    private IReadOnlyList<RollupBucket> _chartBuckets = Array.Empty<RollupBucket>();

    [ObservableProperty]
    private IReadOnlyList<EnergyGapRecord> _chartGaps = Array.Empty<EnergyGapRecord>();

    [ObservableProperty]
    private bool _isDarkTheme = true;

    [ObservableProperty]
    private string _languageCode = "vi-VN";

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private bool _hasSufficientInsights;

    [ObservableProperty]
    private string _technicalHeaderNote = string.Empty;

    public ObservableCollection<PowerAllocationItem> ComponentAllocations { get; } = [];
    public ObservableCollection<OverviewInsightItem> Insights { get; } = [];

    public OverviewViewModel(
        AppStateStore store,
        ThemeService theme,
        LocalizationService localization,
        ITelemetryDatabase database,
        IpcPipeClient ipc,
        AnalyticsQueryService analytics,
        EnergyForecasterAndSimulator forecaster,
        SmartInsightsAdvisor advisor)
    {
        _store = store;
        _theme = theme;
        _localization = localization;
        _database = database;
        _ipc = ipc;
        _analytics = analytics;
        _forecaster = forecaster;
        _advisor = advisor;

        IsDarkTheme = _theme.IsDarkActive;
        LanguageCode = _localization.CurrentLanguage;
        IsAdvancedMode = _store.Settings.IsAdvancedMode;

        _store.SnapshotUpdated += OnSnapshotUpdated;
        _store.SettingsUpdated += OnSettingsUpdated;
        _theme.ThemeOrMotionChanged += OnThemeChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        RefreshFromSnapshot();
    }

    private void OnSnapshotUpdated(object? sender, EventArgs e) => RefreshFromSnapshot();

    private void OnSettingsUpdated(object? sender, EventArgs e)
    {
        IsAdvancedMode = _store.Settings.IsAdvancedMode;
        RefreshFromSnapshot();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        IsDarkTheme = _theme.IsDarkActive;
        OnPropertyChanged(nameof(OverallMeasurementType));
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        LanguageCode = _localization.CurrentLanguage;
        RefreshFromSnapshot();
        _ = RefreshInsightsAsync(force: true);
    }

    public async Task OnActivatedAsync()
    {
        RefreshFromSnapshot();
        if (SelectedChartRange != 0)
        {
            await LoadChartRangeAsync();
        }
        await RefreshInsightsAsync(force: false);
    }

    partial void OnSelectedChartRangeChanged(int value)
    {
        if (value == 0)
        {
            ChartBuckets = _store.GetLiveHistoryCopy();
            ChartGaps = Array.Empty<EnergyGapRecord>();
        }
        else
        {
            _ = LoadChartRangeAsync();
        }
    }

    [RelayCommand]
    private void SelectChartRange(string? indexText)
    {
        if (int.TryParse(indexText, out int idx))
        {
            SelectedChartRange = Math.Clamp(idx, 0, 3);
        }
    }

    private async Task LoadChartRangeAsync()
    {
        var vnTz = EvnReferenceSeeds.GetVietnamTimeZone();
        var nowUtc = DateTimeOffset.UtcNow;
        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, vnTz).DateTime);

        DateOnly startDate = SelectedChartRange switch
        {
            1 => localToday,
            2 => localToday.AddDays(-6),
            _ => new DateOnly(localToday.Year, localToday.Month, 1)
        };

        var startLocal = startDate.ToDateTime(TimeOnly.MinValue);
        var fromUtc = new DateTimeOffset(startLocal, vnTz.GetUtcOffset(startLocal)).ToUniversalTime();
        var resolution = SelectedChartRange switch
        {
            1 => TimelineResolution.Minute,
            2 => TimelineResolution.Hour,
            _ => TimelineResolution.Hour
        };

        var query = new TimelineQuery(fromUtc, nowUtc, resolution, 1500);
        TimelineSeriesResult? result = null;
        try
        {
            result = await _ipc.GetRecentTimelineAsync(query);
        }
        catch
        {
        }

        result ??= await _database.GetTimelineAsync(query);
        if (result.Buckets.Count == 0 && resolution != TimelineResolution.Raw)
        {
            result = await _database.GetTimelineAsync(query with { Resolution = TimelineResolution.Raw });
        }

        ChartBuckets = result.Buckets;
        ChartGaps = result.Gaps;
    }

    private void RefreshFromSnapshot()
    {
        var lang = _localization.CurrentLanguage;
        bool vi = _localization.IsVietnamese;
        var snap = _store.CurrentSnapshot;

        if (SelectedChartRange == 0)
        {
            ChartBuckets = _store.GetLiveHistoryCopy();
            ChartGaps = Array.Empty<EnergyGapRecord>();
        }

        if (snap is null)
        {
            PTotalText = "— W";
            ProvenanceText = WattScopeFormatter.LocalizeMeasurementType(MeasurementType.Unavailable, lang);
            OverallMeasurementType = MeasurementType.Unavailable;
            PowerStateText = WattScopeFormatter.LocalizePowerState(PowerStateKind.Unknown, lang);
            HourlyBurnText = vi ? "0 đ/giờ" : "0 đ/hr";
            TodayEnergyText = WattScopeFormatter.FormatKwh(0.0, lang);
            TodayCostText = WattScopeFormatter.FormatVnd(0m, lang);
            MonthEnergyText = WattScopeFormatter.FormatKwh(0.0, lang);
            MonthCostText = WattScopeFormatter.FormatVnd(0m, lang);
            HasSufficientForecastData = false;
            MonthEndForecastMainText = _localization.Get("Common.CollectingData");
            MonthEndForecastDetailText = _localization.Get("Overview.ForecastInsufficientSub");
            ComponentAllocations.Clear();
            return;
        }

        var b = snap.Breakdown;
        PTotalText = WattScopeFormatter.FormatWatts(b.PTotalWatts, lang);
        OverallMeasurementType = b.OverallMeasurementType;
        ProvenanceText = WattScopeFormatter.LocalizeMeasurementType(b.OverallMeasurementType, lang);
        PowerStateText = WattScopeFormatter.LocalizePowerState(snap.ActivePowerState, lang);

        TodayEnergyText = WattScopeFormatter.FormatKwh(snap.TodayEnergyKwh, lang);
        TodayCostText = WattScopeFormatter.FormatVnd(snap.TodayCostVnd, lang);
        MonthEnergyText = WattScopeFormatter.FormatKwh(snap.MonthEnergyKwh, lang);
        MonthCostText = WattScopeFormatter.FormatVnd(snap.MonthCostVnd, lang);

        var tariff = _store.ActiveTariff;
        decimal cumKwh = (_store.Settings.BillingMode == BillingCalculationMode.HouseholdIncremental
            ? _store.Settings.BaseHouseholdMonthlyKwh
            : 0m) + (decimal)snap.MonthEnergyKwh;

        var sortedTiers = tariff.Tiers.OrderBy(t => t.FromKwhInclusive).ToList();
        var activeTier = sortedTiers.FirstOrDefault(t => cumKwh >= t.FromKwhInclusive && (t.ToKwhExclusive is null || cumKwh < t.ToKwhExclusive))
            ?? sortedTiers.LastOrDefault();

        if (activeTier is not null)
        {
            decimal vatFactor = _store.Settings.IncludeVat ? (1m + tariff.VatRate) : 1m;
            decimal rateIncVat = _store.Settings.BillingMode == BillingCalculationMode.FixedRate
                ? _store.Settings.FixedRateVnd * vatFactor
                : activeTier.UnitPriceExVatVnd * vatFactor;

            decimal hourlyVnd = (decimal)(b.PTotalWatts / 1000.0) * rateIncVat;
            HourlyBurnText = $"{WattScopeFormatter.FormatVnd(hourlyVnd, lang)}/{(vi ? "giờ" : "hr")}";
            ActiveEvnTierText = vi
                ? $"Bậc {activeTier.TierNumber} · {WattScopeFormatter.FormatVnd(activeTier.UnitPriceExVatVnd, lang)}/kWh"
                : $"Tier {activeTier.TierNumber} · {WattScopeFormatter.FormatVnd(activeTier.UnitPriceExVatVnd, lang)}/kWh";
        }

        // Forecast using real active telemetry coverage from M2 snapshot
        var vnTz = EvnReferenceSeeds.GetVietnamTimeZone();
        var vnNow = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, vnTz).DateTime);
        var (cycleStart, cycleEnd) = AnalyticsQueryService.ResolveBillingCycleDates(vnNow, _store.Settings.BillingCycleStartDay);
        var forecast = _forecaster.ForecastCycleAndYear(
            (decimal)Math.Max(0.0, snap.MonthEnergyKwh),
            cycleStart,
            cycleEnd,
            vnNow,
            tariff,
            _store.Settings.BaseHouseholdMonthlyKwh,
            _store.Settings.BillingMode,
            _store.Settings.FixedRateVnd,
            _store.Settings.IncludeVat,
            recentDailySlices: null,
            firstTelemetryDateInCycle: snap.FirstTelemetryDateInCycle,
            validTelemetryHours: snap.ValidTelemetryHours,
            validTelemetryDays: snap.ValidTelemetryDays);

        HasSufficientForecastData = forecast.HasSufficientData;
        if (!forecast.HasSufficientData)
        {
            MonthEndForecastMainText = _localization.Get("Common.CollectingData");
            MonthEndForecastDetailText = _localization.Get("Overview.ForecastInsufficientSub");
        }
        else
        {
            MonthEndForecastMainText = WattScopeFormatter.FormatVnd(forecast.ProjectedMonthCostIncVatVnd, lang);
            var projKwh = WattScopeFormatter.FormatKwh((double)forecast.ProjectedMonthKwh, lang);
            MonthEndForecastDetailText = vi
                ? $"~{projKwh} ({forecast.ValidTelemetryDays} ngày có dữ liệu)"
                : $"~{projKwh} ({forecast.ValidTelemetryDays} active days)";
        }

        TechnicalHeaderNote = IsAdvancedMode
            ? $"P_Total={b.PTotalWatts:F1}W | P_PC_AC={b.PPcAcWatts:F1}W | P_DC={b.PDcWatts:F1}W | Mode={b.OperatingMode} | Valid={snap.ValidTelemetryHours:F1}h"
            : string.Empty;

        RebuildAllocations(b, lang, vi);

        if ((DateTimeOffset.UtcNow - _lastInsightFetchUtc).TotalSeconds > 60)
        {
            _ = RefreshInsightsAsync(force: false);
        }
    }

    private void RebuildAllocations(PowerBreakdown b, string lang, bool vi)
    {
        var dcSummary = b.SummarizeDcComponents();
        var total = Math.Max(1.0, b.PTotalWatts);

        var items = new List<PowerAllocationItem>
        {
            new(
                vi ? "Bộ xử lý (CPU)" : "Processor (CPU)",
                WattScopeFormatter.FormatWatts(dcSummary.CpuWatts, lang),
                Math.Clamp(dcSummary.CpuWatts / total * 100.0, 0.0, 100.0),
                ResolveCategoryProvenance(b, [ComponentCategory.CpuPackage, ComponentCategory.CpuCore], lang),
                "Emerald"),
            new(
                vi ? "Card đồ họa (GPU)" : "Graphics (GPU)",
                WattScopeFormatter.FormatWatts(dcSummary.GpuWatts, lang),
                Math.Clamp(dcSummary.GpuWatts / total * 100.0, 0.0, 100.0),
                ResolveCategoryProvenance(b, [ComponentCategory.GpuBoard, ComponentCategory.GpuCore], lang),
                "Info"),
            new(
                vi ? "Linh kiện khác (RAM/SSD/Quạt)" : "Other Components (RAM/SSD/Fans)",
                WattScopeFormatter.FormatWatts(dcSummary.OtherDcWatts, lang),
                Math.Clamp(dcSummary.OtherDcWatts / total * 100.0, 0.0, 100.0),
                WattScopeFormatter.LocalizeMeasurementType(MeasurementType.Estimated, lang),
                "Violet"),
            new(
                vi ? "Tổn hao bộ nguồn (PSU)" : "PSU Conversion Loss",
                WattScopeFormatter.FormatWatts(b.PPsuLossWatts, lang),
                Math.Clamp(b.PPsuLossWatts / total * 100.0, 0.0, 100.0),
                WattScopeFormatter.LocalizeMeasurementType(
                    _store.Settings.PowerModel.Psu.IsUserConfigured ? MeasurementType.UserConfigured : MeasurementType.Estimated,
                    lang),
                "Warning"),
            new(
                vi ? "Màn hình" : "Monitors",
                WattScopeFormatter.FormatWatts(b.PMonitorsWatts, lang),
                Math.Clamp(b.PMonitorsWatts / total * 100.0, 0.0, 100.0),
                ResolveCategoryProvenance(b, [ComponentCategory.Monitor], lang),
                "Emerald")
        };

        if (b.PExternalWatts > 0.05)
        {
            items.Add(new(
                vi ? "Thiết bị ngoài" : "External Devices",
                WattScopeFormatter.FormatWatts(b.PExternalWatts, lang),
                Math.Clamp(b.PExternalWatts / total * 100.0, 0.0, 100.0),
                WattScopeFormatter.LocalizeMeasurementType(MeasurementType.UserConfigured, lang),
                "Info"));
        }

        ComponentAllocations.Clear();
        foreach (var item in items)
        {
            ComponentAllocations.Add(item);
        }
    }

    private static string ResolveCategoryProvenance(PowerBreakdown b, ComponentCategory[] cats, string lang)
    {
        var match = b.ComponentSamples.FirstOrDefault(s => cats.Contains(s.Category));
        return WattScopeFormatter.LocalizeMeasurementType(match?.MeasurementType ?? MeasurementType.Estimated, lang);
    }

    private async Task RefreshInsightsAsync(bool force)
    {
        var snap = _store.CurrentSnapshot;
        if (snap is null)
        {
            HasSufficientInsights = false;
            Insights.Clear();
            return;
        }

        if (!force && (DateTimeOffset.UtcNow - _lastInsightFetchUtc).TotalSeconds < 60)
        {
            return;
        }

        _lastInsightFetchUtc = DateTimeOffset.UtcNow;
        try
        {
            var report = await _analytics.GetBillingCycleReportAsync(_store.Settings);
            var raw = _advisor.Analyze(
                snap.Breakdown,
                report,
                _store.Settings,
                _store.ActiveTariff,
                snap.ActivePowerState,
                requireSufficientData: true);

            var lang = _localization.CurrentLanguage;
            Insights.Clear();
            foreach (var item in raw.Take(3))
            {
                var savings = item.EstimatedMonthlySavingsVnd > 0m
                    ? $"~{WattScopeFormatter.FormatVnd(item.EstimatedMonthlySavingsVnd, lang)}/{(_localization.IsVietnamese ? "tháng" : "mo")}"
                    : (_localization.IsVietnamese ? "Cải thiện độ chính xác" : "Accuracy improvement");

                Insights.Add(new OverviewInsightItem(
                    item.Id,
                    _localization.Get(item.TitleKey, item.TitleKey),
                    _localization.Get(item.DescriptionKey, item.DescriptionKey),
                    savings,
                    item.Severity));
            }
            HasSufficientInsights = Insights.Count > 0;
        }
        catch
        {
            HasSufficientInsights = false;
        }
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
