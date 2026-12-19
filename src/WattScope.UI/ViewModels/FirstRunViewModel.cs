using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Core.Enums;
using WattScope.Core.Models;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class FirstRunViewModel : ObservableObject
{
    private readonly AppStateStore _store;
    private readonly LocalizationService _localization;
    private readonly ThemeService _themeService;
    private readonly BackgroundHostLauncher _hostLauncher;

    [ObservableProperty]
    private int _currentStep = 1; // 1..3

    // Step 1: Appearance & Language
    [ObservableProperty]
    private string _selectedLanguage = "vi-VN";

    [ObservableProperty]
    private ThemePreference _selectedTheme = ThemePreference.Dark;

    [ObservableProperty]
    private bool _isAdvancedMode;

    // Step 2: Quick Hardware Setup
    [ObservableProperty]
    private string _detectedHardwareSummary = "Đang dò cấu hình phần cứng...";

    [ObservableProperty]
    private PsuPresetKind _selectedPsuPreset = PsuPresetKind.Generic450W;

    [ObservableProperty]
    private string _detectedMonitorSummary = "Màn hình mặc định (12–32 W)";

    // Step 3: Billing & Background
    [ObservableProperty]
    private BillingCalculationMode _selectedBillingMode = BillingCalculationMode.EvnProgressive;

    [ObservableProperty]
    private decimal _fixedRateVnd = 3000m;

    [ObservableProperty]
    private decimal _baseHouseholdKwh;

    [ObservableProperty]
    private bool _autoStartWithWindows = true;

    [ObservableProperty]
    private bool _continueInBackgroundOnClose = true;

    public bool IsStep1 => CurrentStep == 1;
    public bool IsStep2 => CurrentStep == 2;
    public bool IsStep3 => CurrentStep == 3;
    public string StepBadgeText => _localization.IsVietnamese ? $"Bước {CurrentStep}/3" : $"Step {CurrentStep}/3";
    public bool IsFixedRate => SelectedBillingMode == BillingCalculationMode.FixedRate;
    public bool IsHouseholdMode => SelectedBillingMode == BillingCalculationMode.HouseholdIncremental;

    public ObservableCollection<LabeledOption<string>> LanguageOptions { get; } = [];
    public ObservableCollection<LabeledOption<ThemePreference>> ThemeOptions { get; } = [];
    public ObservableCollection<LabeledOption<PsuPresetKind>> PsuPresetOptions { get; } = [];
    public ObservableCollection<LabeledOption<BillingCalculationMode>> BillingModeOptions { get; } = [];

    public event EventHandler? WizardCompleted;

    public FirstRunViewModel(
        AppStateStore store,
        LocalizationService localization,
        ThemeService themeService,
        BackgroundHostLauncher hostLauncher)
    {
        _store = store;
        _localization = localization;
        _themeService = themeService;
        _hostLauncher = hostLauncher;

        SelectedLanguage = store.Settings.Language;
        SelectedTheme = store.Settings.Theme;
        IsAdvancedMode = store.Settings.IsAdvancedMode;
        SelectedBillingMode = store.Settings.BillingMode;
        FixedRateVnd = store.Settings.FixedRateVnd;
        BaseHouseholdKwh = store.Settings.BaseHouseholdMonthlyKwh;
        ContinueInBackgroundOnClose = store.Settings.MinimizeToTray;

        RebuildOptions();
        PopulateHardwareSummary();
    }

    partial void OnCurrentStepChanged(int value)
    {
        OnPropertyChanged(nameof(IsStep1));
        OnPropertyChanged(nameof(IsStep2));
        OnPropertyChanged(nameof(IsStep3));
        OnPropertyChanged(nameof(StepBadgeText));
    }

    partial void OnSelectedLanguageChanged(string value)
    {
        _localization.SetLanguage(value);
        OnPropertyChanged(nameof(StepBadgeText));
        RebuildOptions();
        PopulateHardwareSummary();
    }

    partial void OnSelectedThemeChanged(ThemePreference value)
    {
        _themeService.SetThemePreference(value);
    }

    partial void OnSelectedBillingModeChanged(BillingCalculationMode value)
    {
        OnPropertyChanged(nameof(IsFixedRate));
        OnPropertyChanged(nameof(IsHouseholdMode));
    }

    private void RebuildOptions()
    {
        bool vi = _localization.IsVietnamese;

        LanguageOptions.Clear();
        LanguageOptions.Add(new("vi-VN", "Tiếng Việt"));
        LanguageOptions.Add(new("en-US", "English"));

        ThemeOptions.Clear();
        foreach (var t in Enum.GetValues<ThemePreference>())
        {
            ThemeOptions.Add(new(t, _localization.LocalizeTheme(t)));
        }

        PsuPresetOptions.Clear();
        PsuPresetOptions.Add(new(PsuPresetKind.Generic450W, vi ? "Generic 450W (Chưa rõ nguồn — giả định ~72%)" : "Generic 450W (Assumed ~72%)"));
        PsuPresetOptions.Add(new(PsuPresetKind.Bronze550W, "550W 80 PLUS Bronze"));
        PsuPresetOptions.Add(new(PsuPresetKind.Gold650W, "650W 80 PLUS Gold"));

        BillingModeOptions.Clear();
        BillingModeOptions.Add(new(BillingCalculationMode.EvnProgressive, _localization.LocalizeBillingMode(BillingCalculationMode.EvnProgressive)));
        BillingModeOptions.Add(new(BillingCalculationMode.FixedRate, _localization.LocalizeBillingMode(BillingCalculationMode.FixedRate)));
        BillingModeOptions.Add(new(BillingCalculationMode.HouseholdIncremental, _localization.LocalizeBillingMode(BillingCalculationMode.HouseholdIncremental)));
    }

    private void PopulateHardwareSummary()
    {
        bool vi = _localization.IsVietnamese;
        var snap = _store.CurrentSnapshot;
        if (snap is null)
        {
            DetectedHardwareSummary = vi
                ? "Hệ thống đang khởi tạo cảm biến CPU/GPU..."
                : "Detecting CPU/GPU hardware sensors...";
            return;
        }

        var cpu = snap.Breakdown.ComponentSamples.FirstOrDefault(s => s.Category == ComponentCategory.CpuPackage)?.SensorName ?? "CPU";
        var gpu = snap.Breakdown.ComponentSamples.FirstOrDefault(s => s.Category is ComponentCategory.GpuBoard or ComponentCategory.GpuCore)?.SensorName ?? "GPU";
        var mon = snap.Breakdown.ComponentSamples.FirstOrDefault(s => s.Category == ComponentCategory.Monitor);

        DetectedHardwareSummary = $"{cpu} · {gpu}";
        if (mon is not null)
        {
            var matched = MonitorProfileCatalog.Match(mon.SensorName);
            DetectedMonitorSummary = matched is not null
                ? $"{matched.DisplayName}: ~{matched.MinWatts:F1}–{matched.MaxWatts:F1} W"
                : $"{mon.SensorName}: ~12–32 W";
        }
    }

    [RelayCommand]
    private void NextStep()
    {
        if (CurrentStep < 3)
        {
            CurrentStep++;
        }
    }

    [RelayCommand]
    private void PrevStep()
    {
        if (CurrentStep > 1)
        {
            CurrentStep--;
        }
    }

    [RelayCommand]
    private async Task SkipAsync()
    {
        await _store.SaveAndReloadSettingsAsync(_store.Settings with
        {
            Language = SelectedLanguage,
            Theme = SelectedTheme,
            IsAdvancedMode = IsAdvancedMode,
            FirstRunCompleted = true
        });
        WizardCompleted?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task FinishAsync()
    {
        var psu = SelectedPsuPreset switch
        {
            PsuPresetKind.Bronze550W => new PsuConfig
            {
                ModelName = "550W 80 PLUS Bronze",
                RatedWatts = 550.0,
                EfficiencyTier = PsuEfficiencyTier.Bronze80Plus,
                IsUserConfigured = true
            },
            PsuPresetKind.Gold650W => new PsuConfig
            {
                ModelName = "650W 80 PLUS Gold",
                RatedWatts = 650.0,
                EfficiencyTier = PsuEfficiencyTier.Gold80Plus,
                IsUserConfigured = true
            },
            _ => new PsuConfig()
        };

        _ = AutoStartManager.SetAutoStart(
            AutoStartWithWindows,
            _hostLauncher.IsWindowsServiceActiveOrStarting(),
            _localization.IsVietnamese);

        await _store.SaveAndReloadSettingsAsync(_store.Settings with
        {
            Language = SelectedLanguage,
            Theme = SelectedTheme,
            IsAdvancedMode = IsAdvancedMode,
            AutoStartService = AutoStartWithWindows,
            MinimizeToTray = ContinueInBackgroundOnClose,
            CloseUiFreesMemory = ContinueInBackgroundOnClose,
            BillingMode = SelectedBillingMode,
            FixedRateVnd = Math.Max(0m, FixedRateVnd),
            BaseHouseholdMonthlyKwh = Math.Max(0m, BaseHouseholdKwh),
            FirstRunCompleted = true,
            PowerModel = _store.Settings.PowerModel with { Psu = psu }
        });

        WizardCompleted?.Invoke(this, EventArgs.Empty);
    }
}
