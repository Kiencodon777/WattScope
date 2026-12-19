using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Core.Enums;
using WattScope.Core.Formatting;
using WattScope.Core.Models;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public interface IPageActivatable
{
    Task OnActivatedAsync();
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly AppStateStore _store;
    private readonly ThemeService _themeService;
    private readonly LocalizationService _localization;
    private readonly IReadOnlyDictionary<NavPage, ObservableObject> _pages;
    private bool _disposed;

    [ObservableProperty]
    private NavPage _selectedPage = NavPage.Overview;

    [ObservableProperty]
    private ObservableObject _currentPageViewModel;

    [ObservableProperty]
    private bool _isSidebarCollapsed;

    [ObservableProperty]
    private bool _isUserSidebarPinned;

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private string _statusBannerText = "Đang kết nối dịch vụ đo...";

    [ObservableProperty]
    private string _collectorBadge = "Ngoại tuyến";

    [ObservableProperty]
    private string _ipcLatencyText = "— ms";

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private bool _isMonitoringPaused;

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
        OverviewViewModel overview,
        DevicesViewModel devices,
        HistoryViewModel history,
        BillingPageViewModel billing,
        SettingsViewModel settings)
    {
        _store = store;
        _themeService = themeService;
        _localization = localization;

        _pages = new Dictionary<NavPage, ObservableObject>
        {
            [NavPage.Overview] = overview,
            [NavPage.Devices] = devices,
            [NavPage.History] = history,
            [NavPage.Billing] = billing,
            [NavPage.Settings] = settings
        };

        _currentPageViewModel = overview;
        _isAdvancedMode = _store.Settings.IsAdvancedMode;
        _isDarkTheme = _themeService.IsDarkActive;
        _isVietnamese = _localization.IsVietnamese;

        _store.SnapshotUpdated += OnSnapshotUpdated;
        _store.SettingsUpdated += OnSettingsUpdated;
        _store.ToastReceived += OnToastReceived;
        _themeService.ThemeOrMotionChanged += OnThemeOrMotionChanged;
        _localization.LanguageChanged += OnLanguageChanged;

        SyncHeaderState();

        if (_store.WasMigratedFromV1)
        {
            ActiveToasts.Add(new AlertNotification(
                "v1-migrated",
                AlertKind.DatabaseIntegrity,
                AlertSeverity.Info,
                _localization.IsVietnamese ? "Nâng cấp WattScope V2" : "Upgraded to WattScope V2",
                _localization.IsVietnamese
                    ? "Đã nâng cấp từ WattScope V1 — giữ nguyên toàn bộ dữ liệu cũ."
                    : "Migrated from WattScope V1 — all historical telemetry preserved.",
                DateTimeOffset.UtcNow,
                "v1-migration"));
        }
    }

    private void OnSnapshotUpdated(object? sender, EventArgs e) => SyncHeaderState();

    private void OnSettingsUpdated(object? sender, EventArgs e)
    {
        if (IsAdvancedMode != _store.Settings.IsAdvancedMode)
        {
            IsAdvancedMode = _store.Settings.IsAdvancedMode;
        }
        SyncHeaderState();
    }

    private void OnToastReceived(object? sender, AlertNotification alert)
    {
        ActiveToasts.Insert(0, alert);
        while (ActiveToasts.Count > 3)
        {
            ActiveToasts.RemoveAt(ActiveToasts.Count - 1);
        }
    }

    private void OnThemeOrMotionChanged(object? sender, EventArgs e)
    {
        IsDarkTheme = _themeService.IsDarkActive;
        IsFullscreenGameReduced = _store.IsFullscreenGameActive && _store.Settings.ReduceMotionInFullscreenGame;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        IsVietnamese = _localization.IsVietnamese;
        SyncHeaderState();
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

    public void UpdateSidebarForWidth(double windowWidth)
    {
        if (!IsUserSidebarPinned)
        {
            IsSidebarCollapsed = windowWidth < 1060.0;
        }
    }

    [RelayCommand]
    private void ToggleSidebar()
    {
        IsSidebarCollapsed = !IsSidebarCollapsed;
        IsUserSidebarPinned = !IsSidebarCollapsed;
    }

    [RelayCommand]
    private void Navigate(NavPage page)
    {
        SelectedPage = page;
    }

    [RelayCommand]
    private async Task SetSimpleModeAsync()
    {
        if (!IsAdvancedMode)
        {
            return;
        }
        IsAdvancedMode = false;
        await _store.SaveAndReloadSettingsAsync(_store.Settings with { IsAdvancedMode = false });
    }

    [RelayCommand]
    private async Task SetAdvancedModeAsync()
    {
        if (IsAdvancedMode)
        {
            return;
        }
        IsAdvancedMode = true;
        await _store.SaveAndReloadSettingsAsync(_store.Settings with { IsAdvancedMode = true });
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
        IsMonitoringPaused = _store.IsMonitoringPaused;
        IsDarkTheme = _themeService.IsDarkActive;
        IsVietnamese = _localization.IsVietnamese;
        IsFullscreenGameReduced = _store.IsFullscreenGameActive && _store.Settings.ReduceMotionInFullscreenGame;

        var lang = _localization.CurrentLanguage;
        bool vi = _localization.IsVietnamese;

        if (!_store.IsConnected)
        {
            CollectorBadge = vi ? "Ngoại tuyến" : "Offline";
        }
        else if (_store.IsMonitoringPaused)
        {
            CollectorBadge = vi ? "Tạm dừng" : "Paused";
        }
        else if (IsAdvancedMode)
        {
            CollectorBadge = vi
                ? $"Đang theo dõi ({_store.ConnectionLabel})"
                : $"Monitoring ({_store.ConnectionLabel})";
        }
        else
        {
            CollectorBadge = vi ? "Đang theo dõi" : "Monitoring";
        }

        IpcLatencyText = _store.IsConnected ? $"{_store.IpcLatencyMs:F1} ms" : "— ms";

        var snap = _store.CurrentSnapshot;
        if (snap is null)
        {
            StatusBannerText = vi
                ? "Đang chờ dữ liệu từ dịch vụ nền..."
                : "Waiting for background telemetry...";
        }
        else
        {
            var watts = WattScopeFormatter.FormatWatts(snap.Breakdown.PTotalWatts, lang);
            var state = WattScopeFormatter.LocalizePowerState(snap.ActivePowerState, lang);
            var prov = WattScopeFormatter.LocalizeMeasurementType(snap.Breakdown.OverallMeasurementType, lang);
            StatusBannerText = $"{watts}  ·  {state}  ·  {prov}";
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
        _store.ToastReceived -= OnToastReceived;
        _themeService.ThemeOrMotionChanged -= OnThemeOrMotionChanged;
        _localization.LanguageChanged -= OnLanguageChanged;

        foreach (var vm in _pages.Values)
        {
            if (vm is IDisposable disp)
            {
                disp.Dispose();
            }
        }
    }
}
