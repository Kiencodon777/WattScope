using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Analytics;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class BillingViewModel : ObservableObject, IPageActivatable
{
    private readonly AppStateStore _store;
    private readonly AnalyticsQueryService _analytics;
    private readonly IBillingEngine _billingEngine;

    [ObservableProperty]
    private BillingCalculationMode _selectedBillingMode = BillingCalculationMode.EvnProgressive;

    [ObservableProperty]
    private decimal _baseHouseholdMonthlyKwh;

    [ObservableProperty]
    private decimal _fixedRateVnd = 3000m;

    [ObservableProperty]
    private bool _includeVat = true;

    [ObservableProperty]
    private int _billingCycleStartDay = 1;

    [ObservableProperty]
    private string _cyclePeriodText = "—";

    [ObservableProperty]
    private decimal _totalPcKwh;

    [ObservableProperty]
    private decimal _costExVatVnd;

    [ObservableProperty]
    private decimal _vatVnd;

    [ObservableProperty]
    private decimal _totalIncVatVnd;

    [ObservableProperty]
    private decimal _evnComparisonVnd;

    [ObservableProperty]
    private decimal _householdComparisonVnd;

    [ObservableProperty]
    private decimal _fixedComparisonVnd;

    [ObservableProperty]
    private string _reconciliationNote = string.Empty;

    [ObservableProperty]
    private string _saveStatus = string.Empty;

    public IReadOnlyList<BillingCalculationMode> BillingModes { get; } = Enum.GetValues<BillingCalculationMode>();
    public ObservableCollection<TierCostLine> TierLines { get; } = [];
    public ObservableCollection<DailyCostAttribution> DailyAttributions { get; } = [];

    public BillingViewModel(AppStateStore store, AnalyticsQueryService analytics, IBillingEngine billingEngine)
    {
        _store = store;
        _analytics = analytics;
        _billingEngine = billingEngine;

        LoadFromSettings();
        _store.SettingsUpdated += (_, _) => LoadFromSettings();
    }

    public Task OnActivatedAsync() => RecalculateAsync();

    private void LoadFromSettings()
    {
        var s = _store.Settings;
        SelectedBillingMode = s.BillingMode;
        BaseHouseholdMonthlyKwh = s.BaseHouseholdMonthlyKwh;
        FixedRateVnd = s.FixedRateVnd;
        IncludeVat = s.IncludeVat;
        BillingCycleStartDay = s.BillingCycleStartDay;
    }

    [RelayCommand]
    private async Task RecalculateAsync()
    {
        var previewSettings = _store.Settings with
        {
            BillingMode = SelectedBillingMode,
            BaseHouseholdMonthlyKwh = Math.Max(0m, BaseHouseholdMonthlyKwh),
            FixedRateVnd = Math.Max(0m, FixedRateVnd),
            IncludeVat = IncludeVat,
            BillingCycleStartDay = Math.Clamp(BillingCycleStartDay, 1, 28)
        };

        var report = await _analytics.GetBillingCycleReportAsync(previewSettings);
        var b = report.Billing;

        CyclePeriodText = $"{b.CycleStartDate:yyyy-MM-dd} → {b.CycleEndDate:yyyy-MM-dd} (Asia/Ho_Chi_Minh)";
        TotalPcKwh = Math.Round(b.TotalPcEnergyKwh, 4);
        CostExVatVnd = b.TotalCostExVatVnd;
        VatVnd = b.VatVnd;
        TotalIncVatVnd = b.TotalCostIncVatVnd;

        TierLines.Clear();
        foreach (var t in b.TierBreakdown)
        {
            TierLines.Add(t);
        }

        DailyAttributions.Clear();
        decimal dailySum = 0m;
        foreach (var d in b.DailyAttributions)
        {
            DailyAttributions.Add(d);
            dailySum += d.CostIncVatVnd;
        }

        ReconciliationNote = $"Sum(Daily) = {dailySum:N0} VNĐ vs Cycle Total = {b.TotalCostIncVatVnd:N0} VNĐ (Drift = {dailySum - b.TotalCostIncVatVnd:N0} VNĐ)";

        // Comparison benchmarks
        var tariff = _store.ActiveTariff;
        EvnComparisonVnd = _billingEngine.CalculateCost(new BillingInput
        {
            CycleStartDate = b.CycleStartDate,
            CycleEndDate = b.CycleEndDate,
            TotalPcEnergyKwh = b.TotalPcEnergyKwh,
            BaseHouseholdEnergyKwh = 0m,
            CalculationMode = BillingCalculationMode.EvnProgressive,
            Schedule = tariff,
            IncludeVat = IncludeVat
        }).TotalCostIncVatVnd;

        HouseholdComparisonVnd = _billingEngine.CalculateCost(new BillingInput
        {
            CycleStartDate = b.CycleStartDate,
            CycleEndDate = b.CycleEndDate,
            TotalPcEnergyKwh = b.TotalPcEnergyKwh,
            BaseHouseholdEnergyKwh = Math.Max(0m, BaseHouseholdMonthlyKwh),
            CalculationMode = BillingCalculationMode.HouseholdIncremental,
            Schedule = tariff,
            IncludeVat = IncludeVat
        }).TotalCostIncVatVnd;

        FixedComparisonVnd = _billingEngine.CalculateCost(new BillingInput
        {
            CycleStartDate = b.CycleStartDate,
            CycleEndDate = b.CycleEndDate,
            TotalPcEnergyKwh = b.TotalPcEnergyKwh,
            BaseHouseholdEnergyKwh = 0m,
            CalculationMode = BillingCalculationMode.FixedRate,
            Schedule = tariff,
            FixedRateVnd = Math.Max(0m, FixedRateVnd),
            IncludeVat = IncludeVat
        }).TotalCostIncVatVnd;
    }

    [RelayCommand]
    private async Task SaveBillingSettingsAsync()
    {
        var updated = _store.Settings with
        {
            BillingMode = SelectedBillingMode,
            BaseHouseholdMonthlyKwh = Math.Max(0m, BaseHouseholdMonthlyKwh),
            FixedRateVnd = Math.Max(0m, FixedRateVnd),
            IncludeVat = IncludeVat,
            BillingCycleStartDay = Math.Clamp(BillingCycleStartDay, 1, 28)
        };
        await _store.SaveAndReloadSettingsAsync(updated);
        await RecalculateAsync();
        SaveStatus = "Billing configuration saved & synced.";
    }
}
