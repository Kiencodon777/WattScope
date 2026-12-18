using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Analytics;
using WattScope.Core.Enums;
using WattScope.Core.Models;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class ForecastSimulatorViewModel : ObservableObject, IPageActivatable
{
    private readonly AppStateStore _store;
    private readonly AnalyticsQueryService _analytics;
    private readonly EnergyForecasterAndSimulator _forecaster;

    [ObservableProperty]
    private decimal _projectedMonthKwh;

    [ObservableProperty]
    private decimal _projectedMonthCostVnd;

    [ObservableProperty]
    private decimal _projectedYearKwh;

    [ObservableProperty]
    private decimal _projectedYearCostVnd;

    [ObservableProperty]
    private string _trendSummary = "—";

    [ObservableProperty]
    private string _cycleProgressText = "—";

    // What-If Simulator inputs
    [ObservableProperty]
    private double _deltaWatts = 150.0;

    [ObservableProperty]
    private double _hoursPerDay = 4.0;

    [ObservableProperty]
    private int _daysPerMonth = 30;

    [ObservableProperty]
    private decimal _simBaseHouseholdKwh = 200m;

    [ObservableProperty]
    private bool _simUseFixedRate;

    [ObservableProperty]
    private decimal _simFixedRateVnd = 3000m;

    [ObservableProperty]
    private bool _simIncludeVat = true;

    // Simulation outputs
    [ObservableProperty]
    private decimal _simMonthlyKwhDelta;

    [ObservableProperty]
    private decimal _simMonthlyCostDeltaVnd;

    [ObservableProperty]
    private decimal _simAnnualKwhDelta;

    [ObservableProperty]
    private decimal _simAnnualCostDeltaVnd;

    [ObservableProperty]
    private decimal _simMarginalRateVnd;

    public ForecastSimulatorViewModel(
        AppStateStore store,
        AnalyticsQueryService analytics,
        EnergyForecasterAndSimulator forecaster)
    {
        _store = store;
        _analytics = analytics;
        _forecaster = forecaster;
        SimBaseHouseholdKwh = store.Settings.BaseHouseholdMonthlyKwh;
        SimFixedRateVnd = store.Settings.FixedRateVnd;
        SimIncludeVat = store.Settings.IncludeVat;
        RunSimulation();
    }

    public Task OnActivatedAsync() => RefreshForecastAsync();

    partial void OnDeltaWattsChanged(double value) => RunSimulation();
    partial void OnHoursPerDayChanged(double value) => RunSimulation();
    partial void OnDaysPerMonthChanged(int value) => RunSimulation();
    partial void OnSimBaseHouseholdKwhChanged(decimal value) => RunSimulation();
    partial void OnSimUseFixedRateChanged(bool value) => RunSimulation();
    partial void OnSimFixedRateVndChanged(decimal value) => RunSimulation();
    partial void OnSimIncludeVatChanged(bool value) => RunSimulation();

    [RelayCommand]
    private async Task RefreshForecastAsync()
    {
        var s = _store.Settings;
        var report = await _analytics.GetBillingCycleReportAsync(s);
        var vnNow = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).DateTime);
        var dailySlices = report.Billing.DailyAttributions
            .Select(d => new DailyEnergySlice(d.Date, d.PcEnergyKwh))
            .ToList();

        var forecast = _forecaster.ForecastCycleAndYear(
            report.Billing.TotalPcEnergyKwh,
            report.CycleStartDate,
            report.CycleEndDate,
            vnNow,
            _store.ActiveTariff,
            s.BaseHouseholdMonthlyKwh,
            s.BillingMode,
            s.FixedRateVnd,
            s.IncludeVat,
            dailySlices);

        ProjectedMonthKwh = forecast.ProjectedMonthKwh;
        ProjectedMonthCostVnd = forecast.ProjectedMonthCostIncVatVnd;
        ProjectedYearKwh = forecast.ProjectedYearKwh;
        ProjectedYearCostVnd = forecast.ProjectedYearCostIncVatVnd;
        TrendSummary = forecast.TrendSummary;
        CycleProgressText = $"{forecast.DaysElapsed} / {forecast.DaysInCycle} days";
        RunSimulation();
    }

    [RelayCommand]
    private void RunSimulation()
    {
        var scenario = new SimulationScenario(
            "What-If",
            DeltaWatts,
            HoursPerDay,
            DaysPerMonth,
            _store.ActiveTariff,
            Math.Max(0m, SimBaseHouseholdKwh),
            SimIncludeVat);

        var mode = SimUseFixedRate ? BillingCalculationMode.FixedRate : BillingCalculationMode.HouseholdIncremental;
        var res = _forecaster.SimulateScenario(scenario, mode, Math.Max(0m, SimFixedRateVnd));

        SimMonthlyKwhDelta = res.MonthlyKwhDelta;
        SimMonthlyCostDeltaVnd = res.MonthlyCostDeltaVnd;
        SimAnnualKwhDelta = res.AnnualKwhDelta;
        SimAnnualCostDeltaVnd = res.AnnualCostDeltaVnd;
        SimMarginalRateVnd = res.EffectiveMarginalRatePerKwhVnd;
    }
}
