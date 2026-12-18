using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using WattScope.Analytics;
using WattScope.BillingEngine;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Models;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class DashboardViewModel : ObservableObject
{
    private readonly AppStateStore _store;
    private readonly ThemeService _theme;
    private readonly LocalizationService _localization;
    private readonly EnergyForecasterAndSimulator _forecaster;

    [ObservableProperty]
    private string _pTotalText = "— W";

    [ObservableProperty]
    private string _pPcAcText = "— W";

    [ObservableProperty]
    private string _pDcText = "— W";

    [ObservableProperty]
    private string _pPsuLossText = "— W";

    [ObservableProperty]
    private string _pMonitorsText = "— W";

    [ObservableProperty]
    private string _pExternalText = "— W";

    [ObservableProperty]
    private string _todayEnergyText = "0.000 kWh";

    [ObservableProperty]
    private string _todayCostText = "0 VNĐ";

    [ObservableProperty]
    private string _monthEnergyText = "0.000 kWh";

    [ObservableProperty]
    private string _monthCostText = "0 VNĐ";

    [ObservableProperty]
    private string _monthEndForecastCostText = "0 VNĐ";

    [ObservableProperty]
    private string _monthEndForecastDetailText = "—";

    [ObservableProperty]
    private string _cpuWattsText = "— W";

    [ObservableProperty]
    private string _gpuWattsText = "— W";

    [ObservableProperty]
    private string _otherDcWattsText = "— W";

    [ObservableProperty]
    private string _peakPowerText = "— W";

    [ObservableProperty]
    private string _averagePowerText = "— W";

    [ObservableProperty]
    private string _uptimeText = "—";

    [ObservableProperty]
    private string _activeTariffTitleText = "—";

    [ObservableProperty]
    private string _activeTariffVersionText = "—";

    [ObservableProperty]
    private string _hourlyBurnText = "0 VNĐ/h";

    [ObservableProperty]
    private string _activeEvnTierText = "Tier 1";

    [ObservableProperty]
    private double _evnTierProgressPercent;

    [ObservableProperty]
    private string _powerStateText = "Unknown";

    [ObservableProperty]
    private string _confidenceSummaryText = "—";

    [ObservableProperty]
    private MeasurementType _overallMeasurementType = MeasurementType.Unavailable;

    [ObservableProperty]
    private string _psuSummaryText = "—";

    [ObservableProperty]
    private bool _showTariffUnverifiedBanner;

    [ObservableProperty]
    private bool _showPsuUncalibratedBanner;

    [ObservableProperty]
    private bool _isDarkTheme = true;

    [ObservableProperty]
    private IReadOnlyList<RollupBucket> _liveChartBuckets = Array.Empty<RollupBucket>();

    public ObservableCollection<TelemetrySample> TopComponents { get; } = [];
    public ObservableCollection<AppEnergySample> TopApps { get; } = [];
    public ObservableCollection<string> ActiveWarnings { get; } = [];

    public DashboardViewModel(
        AppStateStore store,
        ThemeService theme,
        LocalizationService localization,
        EnergyForecasterAndSimulator? forecaster = null)
    {
        _store = store;
        _theme = theme;
        _localization = localization;
        _forecaster = forecaster ?? new EnergyForecasterAndSimulator(new VietnamBillingEngine());
        IsDarkTheme = _theme.IsDarkActive;

        _store.SnapshotUpdated += (_, _) => Refresh();
        _theme.ThemeOrMotionChanged += (_, _) => IsDarkTheme = _theme.IsDarkActive;
        _localization.LanguageChanged += (_, _) => Refresh();
        Refresh();
    }

    private void Refresh()
    {
        var snap = _store.CurrentSnapshot;
        var buckets = _store.GetLiveHistoryCopy();
        LiveChartBuckets = buckets;

        var tariff = _store.ActiveTariff;
        ShowTariffUnverifiedBanner = !tariff.VerifiedFromOfficialWeb;
        ShowPsuUncalibratedBanner = !_store.Settings.PowerModel.Psu.IsUserConfigured;
        ActiveTariffTitleText = tariff.DecisionTitle;
        ActiveTariffVersionText = tariff.VersionId;

        if (snap is null)
        {
            UptimeText = "—";
            return;
        }

        var b = snap.Breakdown;
        PTotalText = $"{b.PTotalWatts:F1} W";
        PPcAcText = $"{b.PPcAcWatts:F1} W";
        PDcText = $"{b.PDcWatts:F1} W";
        PPsuLossText = $"{b.PPsuLossWatts:F1} W";
        PMonitorsText = $"{b.PMonitorsWatts:F1} W";
        PExternalText = $"{b.PExternalWatts:F1} W";

        var dcSummary = b.SummarizeDcComponents();
        CpuWattsText = $"{dcSummary.CpuWatts:F1} W";
        GpuWattsText = $"{dcSummary.GpuWatts:F1} W";
        OtherDcWattsText = $"{dcSummary.OtherDcWatts:F1} W";

        double bufferPeak = buckets.Count > 0 ? buckets.Max(x => x.MaxWatts) : 0.0;
        double peakW = Math.Max(snap.TodayPeakWatts, Math.Max(bufferPeak, b.PTotalWatts));
        PeakPowerText = $"{peakW:F1} W";

        double avgW = snap.TodayAvgWatts > 0.0
            ? snap.TodayAvgWatts
            : (buckets.Count > 0 ? buckets.Average(x => x.AvgWatts) : b.PTotalWatts);
        AveragePowerText = $"{avgW:F1} W";

        UptimeText = FormatUptime(snap.ServiceStatus?.UptimeSeconds ?? _store.ServiceStatus?.UptimeSeconds);

        TodayEnergyText = $"{snap.TodayEnergyKwh:F3} kWh";
        TodayCostText = $"{snap.TodayCostVnd:N0} VNĐ";
        MonthEnergyText = $"{snap.MonthEnergyKwh:F3} kWh";
        MonthCostText = $"{snap.MonthCostVnd:N0} VNĐ";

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
            _store.Settings.IncludeVat);
        MonthEndForecastCostText = $"{forecast.ProjectedMonthCostIncVatVnd:N0} VNĐ";
        MonthEndForecastDetailText = $"~{forecast.ProjectedMonthKwh:F1} kWh ({forecast.DaysElapsed}/{forecast.DaysInCycle}d)";

        OverallMeasurementType = b.OverallMeasurementType;
        ConfidenceSummaryText = $"{b.OverallConfidence.Level} (±{b.OverallConfidence.ErrorMarginPercent:F0}%) · {b.OverallConfidence.Assumptions}";
        PowerStateText = snap.ActivePowerState.ToString();
        PsuSummaryText = $"{_store.Settings.PowerModel.Psu.ModelName} · η {b.PsuEfficiency * 100.0:F1}% @ {b.PsuLoadFraction * 100.0:F1}%";

        // Active EVN tier & hourly burn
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
            HourlyBurnText = $"{hourlyVnd:N0} VNĐ/h";

            string toLbl = activeTier.ToKwhExclusive.HasValue ? $"{activeTier.ToKwhExclusive.Value:N0} kWh" : "∞";
            ActiveEvnTierText = _localization.IsVietnamese
                ? $"Bậc {activeTier.TierNumber} ({activeTier.FromKwhInclusive:N0}–{toLbl}) · {activeTier.UnitPriceExVatVnd:N0} đ"
                : $"Tier {activeTier.TierNumber} ({activeTier.FromKwhInclusive:N0}–{toLbl}) · {activeTier.UnitPriceExVatVnd:N0} đ";

            if (activeTier.ToKwhExclusive.HasValue && activeTier.ToKwhExclusive.Value > activeTier.FromKwhInclusive)
            {
                EvnTierProgressPercent = Math.Clamp(
                    (double)((cumKwh - activeTier.FromKwhInclusive) / (activeTier.ToKwhExclusive.Value - activeTier.FromKwhInclusive)) * 100.0,
                    0.0, 100.0);
            }
            else
            {
                EvnTierProgressPercent = 100.0;
            }
        }

        TopComponents.Clear();
        var excluded = new HashSet<string>(b.ExcludedSensorIds, StringComparer.OrdinalIgnoreCase);
        foreach (var c in b.ComponentSamples.Where(s => !excluded.Contains(s.SensorId)).OrderByDescending(s => s.PowerWatts ?? -1).Take(12))
        {
            TopComponents.Add(c);
        }

        TopApps.Clear();
        foreach (var app in snap.TopApps.Take(6))
        {
            TopApps.Add(app);
        }

        ActiveWarnings.Clear();
        foreach (var w in snap.Warnings)
        {
            ActiveWarnings.Add(w);
        }
    }

    private static string FormatUptime(double? uptimeSeconds)
    {
        if (uptimeSeconds is not double secs || !double.IsFinite(secs) || secs < 0.0)
        {
            return "—";
        }

        var ts = TimeSpan.FromSeconds(secs);
        if (ts.TotalDays >= 1.0)
        {
            return $"{(int)ts.TotalDays}d {ts.Hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
        }

        return $"{ts.Hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
    }
}
