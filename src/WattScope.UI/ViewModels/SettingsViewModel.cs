using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Core.Enums;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppStateStore _store;
    private readonly ThemeService _themeService;

    [ObservableProperty]
    private SamplingPolicy _selectedSamplingPolicy = SamplingPolicy.Sec1;

    [ObservableProperty]
    private ThemePreference _selectedTheme = ThemePreference.Dark;

    [ObservableProperty]
    private string _selectedLanguage = "vi-VN";

    [ObservableProperty]
    private bool _enableWin11Mica = true;

    [ObservableProperty]
    private bool _reduceMotion;

    [ObservableProperty]
    private bool _reduceMotionInFullscreenGame = true;

    [ObservableProperty]
    private bool _minimizeToTray = true;

    [ObservableProperty]
    private bool _autoStartService;

    [ObservableProperty]
    private int _rawRetentionDays = 7;

    [ObservableProperty]
    private int _minuteRetentionDays = 90;

    [ObservableProperty]
    private int _hourRetentionDays = 730;

    [ObservableProperty]
    private int _appRetentionDays = 30;

    [ObservableProperty]
    private string _saveStatus = string.Empty;

    public IReadOnlyList<SamplingPolicy> SamplingPolicies { get; } = Enum.GetValues<SamplingPolicy>();
    public IReadOnlyList<ThemePreference> Themes { get; } = Enum.GetValues<ThemePreference>();
    public IReadOnlyList<string> Languages { get; } = ["vi-VN", "en-US"];

    public SettingsViewModel(AppStateStore store, ThemeService themeService)
    {
        _store = store;
        _themeService = themeService;
        LoadFromSettings();
        _store.SettingsUpdated += (_, _) => LoadFromSettings();
    }

    private void LoadFromSettings()
    {
        var s = _store.Settings;
        SelectedSamplingPolicy = s.SamplingPolicy;
        SelectedTheme = s.Theme;
        SelectedLanguage = s.Language;
        ReduceMotion = s.ReduceMotion;
        ReduceMotionInFullscreenGame = s.ReduceMotionInFullscreenGame;
        MinimizeToTray = s.MinimizeToTray;
        AutoStartService = s.AutoStartService;
        RawRetentionDays = s.RawRetentionDays;
        MinuteRetentionDays = s.MinuteRetentionDays;
        HourRetentionDays = s.HourRetentionDays;
        AppRetentionDays = s.AppRetentionDays;
        EnableWin11Mica = _themeService.EnableDwmBackdrop;
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        _themeService.EnableDwmBackdrop = EnableWin11Mica;

        var updated = _store.Settings with
        {
            SamplingPolicy = SelectedSamplingPolicy,
            Theme = SelectedTheme,
            Language = SelectedLanguage,
            ReduceMotion = ReduceMotion,
            ReduceMotionInFullscreenGame = ReduceMotionInFullscreenGame,
            MinimizeToTray = MinimizeToTray,
            AutoStartService = AutoStartService,
            RawRetentionDays = Math.Clamp(RawRetentionDays, 1, 90),
            MinuteRetentionDays = Math.Clamp(MinuteRetentionDays, 7, 365),
            HourRetentionDays = Math.Clamp(HourRetentionDays, 30, 3650),
            AppRetentionDays = Math.Clamp(AppRetentionDays, 1, 365)
        };

        await _store.SaveAndReloadSettingsAsync(updated);
        await _store.SetSamplingPolicyAsync(SelectedSamplingPolicy);
        SaveStatus = "Settings saved & applied across UI and collector.";
    }
}
