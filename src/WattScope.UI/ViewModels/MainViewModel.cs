using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Core.Enums;
using WattScope.Core.Models;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppStateStore _store;
    private readonly ThemeService _themeService;
    private readonly LocalizationService _localization;
    private readonly IReadOnlyDictionary<NavPage, ObservableObject> _pages;

    [ObservableProperty]
    private NavPage _selectedPage = NavPage.Dashboard;

    [ObservableProperty]
    private ObservableObject _currentPageViewModel;

    [ObservableProperty]
    private string _statusBannerText = "Connecting to collector...";

    [ObservableProperty]
    private string _collectorBadge = "Offline";

    [ObservableProperty]
    private string _ipcLatencyText = "— ms";

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private bool _isMiniMonitorOpen;

    [ObservableProperty]
    private bool _isDarkTheme = true;

    [ObservableProperty]
    private bool _isVietnamese = true;

    [ObservableProperty]
    private bool _isFullscreenGameReduced;

    public ObservableCollection<AlertNotification> ActiveToasts { get; } = [];

    public event EventHandler? ToggleMiniMonitorRequested;

    public MainViewModel(
        AppStateStore store,
        ThemeService themeService,
        LocalizationService localization,
        DashboardViewModel dashboard,
        ComponentsViewModel components,
        PowerFlowViewModel powerFlow,
        ApplicationsViewModel applications,
        TimelineViewModel timeline,
        BillingViewModel billing,
        TariffManagerViewModel tariffManager,
        ForecastSimulatorViewModel forecastSimulator,
        SmartMetersViewModel smartMeters,
        CalibrationViewModel calibration,
        InsightsViewModel insights,
        BudgetsAlertsViewModel budgetsAlerts,
        DiagnosticsViewModel diagnostics,
        SettingsViewModel settings)
    {
        _store = store;
        _themeService = themeService;
        _localization = localization;

        _pages = new Dictionary<NavPage, ObservableObject>
        {
            [NavPage.Dashboard] = dashboard,
            [NavPage.Components] = components,
            [NavPage.PowerFlow] = powerFlow,
            [NavPage.Applications] = applications,
            [NavPage.Timeline] = timeline,
            [NavPage.Billing] = billing,
            [NavPage.TariffManager] = tariffManager,
            [NavPage.ForecastSimulator] = forecastSimulator,
            [NavPage.SmartMeters] = smartMeters,
            [NavPage.Calibration] = calibration,
            [NavPage.Insights] = insights,
            [NavPage.BudgetsAlerts] = budgetsAlerts,
            [NavPage.Diagnostics] = diagnostics,
            [NavPage.Settings] = settings
        };

        _currentPageViewModel = dashboard;

        _store.SnapshotUpdated += (_, _) => SyncHeaderState();
        _store.SettingsUpdated += (_, _) => SyncHeaderState();
        _store.ToastReceived += (_, alert) =>
        {
            ActiveToasts.Insert(0, alert);
            while (ActiveToasts.Count > 3)
            {
                ActiveToasts.RemoveAt(ActiveToasts.Count - 1);
            }
        };
        _themeService.ThemeOrMotionChanged += (_, _) =>
        {
            IsDarkTheme = _themeService.IsDarkActive;
            IsFullscreenGameReduced = _store.IsFullscreenGameActive && _store.Settings.ReduceMotionInFullscreenGame;
        };
        _localization.LanguageChanged += (_, _) =>
        {
            IsVietnamese = _localization.IsVietnamese;
            SyncHeaderState();
        };
    }

    partial void OnSelectedPageChanged(NavPage value)
    {
        if (_pages.TryGetValue(value, out var vm))
        {
            CurrentPageViewModel = vm;
            if (vm is IPageActivatable activatable)
            {
                _ = activatable.OnActivatedAsync();
            }
        }
    }

    [RelayCommand]
    private void Navigate(NavPage page)
    {
        SelectedPage = page;
    }

    [RelayCommand]
    private void ToggleMiniMonitor()
    {
        ToggleMiniMonitorRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task QuickToggleThemeAsync()
    {
        var next = _themeService.IsDarkActive ? ThemePreference.Light : ThemePreference.Dark;
        await _store.SaveAndReloadSettingsAsync(_store.Settings with { Theme = next });
    }

    [RelayCommand]
    private async Task QuickToggleLanguageAsync()
    {
        var next = _localization.IsVietnamese ? "en-US" : "vi-VN";
        await _store.SaveAndReloadSettingsAsync(_store.Settings with { Language = next });
    }

    [RelayCommand]
    private void DismissToast(string? alertId)
    {
        if (string.IsNullOrWhiteSpace(alertId))
        {
            return;
        }

        var match = ActiveToasts.FirstOrDefault(t => t.Id == alertId);
        if (match is not null)
        {
            ActiveToasts.Remove(match);
        }
    }

    private void SyncHeaderState()
    {
        IsConnected = _store.IsConnected;
        CollectorBadge = _store.IsConnected ? _store.ConnectionLabel : "Offline";
        IpcLatencyText = _store.IsConnected ? $"{_store.IpcLatencyMs:F1} ms" : "— ms";
        IsDarkTheme = _themeService.IsDarkActive;
        IsVietnamese = _localization.IsVietnamese;
        IsFullscreenGameReduced = _store.IsFullscreenGameActive && _store.Settings.ReduceMotionInFullscreenGame;

        var snap = _store.CurrentSnapshot;
        if (snap is null)
        {
            StatusBannerText = _localization.IsVietnamese
                ? "Đang chờ dữ liệu telemetry từ dịch vụ nền..."
                : "Waiting for telemetry snapshot from collector...";
        }
        else
        {
            StatusBannerText = $"{snap.Breakdown.PTotalWatts:F1} W  ·  {snap.Breakdown.OperatingMode}  ·  {snap.ActivePowerState}";
        }
    }
}

public interface IPageActivatable
{
    Task OnActivatedAsync();
}
