using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Core.Enums;
using WattScope.Core.Models;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class MiniMonitorViewModel : ObservableObject
{
    private readonly AppStateStore _store;
    private readonly LocalizationService _localization;

    [ObservableProperty]
    private string _totalWattsText = "— W";

    [ObservableProperty]
    private string _pcAcWattsText = "PC: — W";

    [ObservableProperty]
    private string _cpuWattsText = "CPU: — W";

    [ObservableProperty]
    private string _gpuWattsText = "GPU: — W";

    [ObservableProperty]
    private string _todayKwhText = "0.000 kWh";

    [ObservableProperty]
    private string _todayCostText = "0 VNĐ";

    [ObservableProperty]
    private string _monthCostText = "Tháng này: 0 VNĐ";

    [ObservableProperty]
    private string _activeTierText = "Bậc 1";

    [ObservableProperty]
    private double _windowOpacity = 0.90;

    [ObservableProperty]
    private bool _isPositionLocked;

    [ObservableProperty]
    private bool _isAlwaysOnTop = true;

    [ObservableProperty]
    private bool _isDarkTheme = true;

    public event EventHandler? ExpandMainRequested;
    public event EventHandler? HideMiniRequested;

    public MiniMonitorViewModel(AppStateStore store, LocalizationService localization, ThemeService themeService)
    {
        _store = store;
        _localization = localization;
        IsDarkTheme = themeService.IsDarkActive;

        _store.SnapshotUpdated += (_, _) => Refresh();
        _localization.LanguageChanged += (_, _) => Refresh();
        themeService.ThemeOrMotionChanged += (_, _) => IsDarkTheme = themeService.IsDarkActive;
        Refresh();
    }

    [RelayCommand]
    private void ExpandMain() => ExpandMainRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void HideMini() => HideMiniRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void ToggleLock() => IsPositionLocked = !IsPositionLocked;

    [RelayCommand]
    private void ToggleAlwaysOnTop() => IsAlwaysOnTop = !IsAlwaysOnTop;

    private void Refresh()
    {
        var snap = _store.CurrentSnapshot;
        if (snap is null)
        {
            TotalWattsText = "— W";
            PcAcWattsText = "Offline";
            CpuWattsText = "CPU: — W";
            GpuWattsText = "GPU: — W";
            MonthCostText = _localization.IsVietnamese ? "Tháng này: 0 VNĐ" : "Month: 0 VNĐ";
            return;
        }

        var dcSummary = snap.Breakdown.SummarizeDcComponents();

        TotalWattsText = $"{snap.Breakdown.PTotalWatts:F1} W";
        PcAcWattsText = $"PC {snap.Breakdown.PPcAcWatts:F1} W · DC {snap.Breakdown.PDcWatts:F1} W";
        CpuWattsText = $"CPU: {dcSummary.CpuWatts:F1} W";
        GpuWattsText = $"GPU: {dcSummary.GpuWatts:F1} W";
        TodayKwhText = $"{snap.TodayEnergyKwh:F3} kWh";
        TodayCostText = $"{snap.TodayCostVnd:N0} VNĐ";
        MonthCostText = _localization.IsVietnamese
            ? $"Tháng này: {snap.MonthCostVnd:N0} VNĐ"
            : $"Month: {snap.MonthCostVnd:N0} VNĐ";

        decimal cumKwh = (_store.Settings.BillingMode == BillingCalculationMode.HouseholdIncremental
            ? _store.Settings.BaseHouseholdMonthlyKwh
            : 0m) + (decimal)snap.MonthEnergyKwh;

        var tier = _store.ActiveTariff.Tiers
            .OrderBy(t => t.FromKwhInclusive)
            .FirstOrDefault(t => cumKwh >= t.FromKwhInclusive && (t.ToKwhExclusive is null || cumKwh < t.ToKwhExclusive))
            ?? _store.ActiveTariff.Tiers.LastOrDefault();

        int tierNo = tier?.TierNumber ?? 1;
        ActiveTierText = _localization.IsVietnamese ? $"EVN Bậc {tierNo}" : $"EVN Tier {tierNo}";
    }
}
