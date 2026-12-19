using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Core.Enums;
using WattScope.Core.Formatting;
using WattScope.Core.Models;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class MiniMonitorViewModel : ObservableObject, IDisposable
{
    private readonly AppStateStore _store;
    private readonly LocalizationService _localization;
    private readonly ThemeService _themeService;
    private bool _disposed;

    [ObservableProperty]
    private string _totalWattsText = "— W";

    [ObservableProperty]
    private string _pcAcWattsText = "PC: — W";

    [ObservableProperty]
    private string _cpuWattsText = "CPU: — W";

    [ObservableProperty]
    private string _gpuWattsText = "GPU: — W";

    [ObservableProperty]
    private string _todayKwhText = "0,000 kWh";

    [ObservableProperty]
    private string _todayCostText = "0 đ";

    [ObservableProperty]
    private string _monthCostText = "Tháng này: 0 đ";

    [ObservableProperty]
    private string _activeTierText = "Bậc 1";

    [ObservableProperty]
    private double _windowOpacity = 0.92;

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
        _themeService = themeService;
        IsDarkTheme = themeService.IsDarkActive;

        _store.SnapshotUpdated += OnSnapshotUpdated;
        _localization.LanguageChanged += OnLanguageChanged;
        _themeService.ThemeOrMotionChanged += OnThemeChanged;
        Refresh();
    }

    private void OnSnapshotUpdated(object? sender, EventArgs e) => Refresh();
    private void OnLanguageChanged(object? sender, EventArgs e) => Refresh();
    private void OnThemeChanged(object? sender, EventArgs e) => IsDarkTheme = _themeService.IsDarkActive;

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
        var lang = _localization.CurrentLanguage;
        bool vi = _localization.IsVietnamese;
        var snap = _store.CurrentSnapshot;
        if (snap is null)
        {
            TotalWattsText = "— W";
            PcAcWattsText = vi ? "Ngoại tuyến" : "Offline";
            CpuWattsText = "CPU: — W";
            GpuWattsText = "GPU: — W";
            TodayKwhText = WattScopeFormatter.FormatKwh(0.0, lang);
            TodayCostText = WattScopeFormatter.FormatVnd(0m, lang);
            MonthCostText = vi ? $"Tháng này: {WattScopeFormatter.FormatVnd(0m, lang)}" : $"Month: {WattScopeFormatter.FormatVnd(0m, lang)}";
            return;
        }

        var dcSummary = snap.Breakdown.SummarizeDcComponents();

        TotalWattsText = WattScopeFormatter.FormatWatts(snap.Breakdown.PTotalWatts, lang);
        PcAcWattsText = $"PC {WattScopeFormatter.FormatWatts(snap.Breakdown.PPcAcWatts, lang)} · DC {WattScopeFormatter.FormatWatts(snap.Breakdown.PDcWatts, lang)}";
        CpuWattsText = $"CPU: {WattScopeFormatter.FormatWatts(dcSummary.CpuWatts, lang)}";
        GpuWattsText = $"GPU: {WattScopeFormatter.FormatWatts(dcSummary.GpuWatts, lang)}";
        TodayKwhText = WattScopeFormatter.FormatKwh(snap.TodayEnergyKwh, lang);
        TodayCostText = WattScopeFormatter.FormatVnd(snap.TodayCostVnd, lang);
        MonthCostText = vi
            ? $"Tháng này: {WattScopeFormatter.FormatVnd(snap.MonthCostVnd, lang)}"
            : $"Month: {WattScopeFormatter.FormatVnd(snap.MonthCostVnd, lang)}";

        decimal cumKwh = (_store.Settings.BillingMode == BillingCalculationMode.HouseholdIncremental
            ? _store.Settings.BaseHouseholdMonthlyKwh
            : 0m) + (decimal)snap.MonthEnergyKwh;

        var tier = _store.ActiveTariff.Tiers
            .OrderBy(t => t.FromKwhInclusive)
            .FirstOrDefault(t => cumKwh >= t.FromKwhInclusive && (t.ToKwhExclusive is null || cumKwh < t.ToKwhExclusive))
            ?? _store.ActiveTariff.Tiers.LastOrDefault();

        int tierNo = tier?.TierNumber ?? 1;
        ActiveTierText = vi ? $"EVN Bậc {tierNo}" : $"EVN Tier {tierNo}";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _store.SnapshotUpdated -= OnSnapshotUpdated;
        _localization.LanguageChanged -= OnLanguageChanged;
        _themeService.ThemeOrMotionChanged -= OnThemeChanged;
    }
}
