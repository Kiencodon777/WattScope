using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using WattScope.Analytics;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Formatting;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.Database;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public enum PsuPresetKind
{
    Generic450W = 0,
    Bronze550W = 1,
    Gold650W = 2,
    Custom = 3
}

public sealed partial class SettingsViewModel : ObservableObject, IPageActivatable, IDisposable
{
    private readonly AppStateStore _store;
    private readonly ThemeService _themeService;
    private readonly LocalizationService _localization;
    private readonly IpcPipeClient _ipc;
    private readonly SqliteTelemetryDatabase _database;
    private readonly AnalyticsQueryService _analytics;
    private readonly ICalibrationService _calibrationService;
    private readonly ReportExporter _exporter;
    private readonly BackgroundHostLauncher _hostLauncher;
    private bool _isLoading;
    private bool _isRevertingMode;
    private bool _disposed;

    // 1. Chung
    [ObservableProperty]
    private string _selectedLanguage = "vi-VN";

    [ObservableProperty]
    private bool _isAdvancedMode;

    [ObservableProperty]
    private bool _autoStartService;

    [ObservableProperty]
    private bool _minimizeToTray = true;

    [ObservableProperty]
    private bool _closeUiFreesMemory = true;

    [ObservableProperty]
    private bool _showMiniMonitor;

    [ObservableProperty]
    private string _autoStartNotice = string.Empty;

    // 2. Giao diện
    [ObservableProperty]
    private ThemePreference _selectedTheme = ThemePreference.Dark;

    [ObservableProperty]
    private bool _enableWin11Mica = true;

    [ObservableProperty]
    private bool _reduceMotion;

    [ObservableProperty]
    private bool _reduceMotionInFullscreenGame = true;

    // 3. Phương pháp đo
    [ObservableProperty]
    private OperatingMode _selectedOperatingMode = OperatingMode.SoftwareEstimation;

    [ObservableProperty]
    private string _measurementModeWarning = string.Empty;

    // 4. Bộ nguồn (PSU)
    [ObservableProperty]
    private PsuPresetKind _selectedPsuPreset = PsuPresetKind.Generic450W;

    [ObservableProperty]
    private string _psuModelName = "Generic 450W (Chưa hiệu chỉnh — giả định ~72%)";

    [ObservableProperty]
    private double _psuRatedWatts = 450.0;

    [ObservableProperty]
    private PsuEfficiencyTier _selectedPsuTier = PsuEfficiencyTier.Uncertified;

    [ObservableProperty]
    private string _psuCalibrationBadgeText = "Chưa hiệu chỉnh";

    // 5. Thiết bị đo điện (Smart Meter) with conditional visibility
    [ObservableProperty]
    private bool _smartMeterEnabled;

    [ObservableProperty]
    private SmartMeterProviderType _selectedSmartMeterProvider = SmartMeterProviderType.HomeAssistant;

    [ObservableProperty]
    private SmartMeterPlugScope _selectedPlugScope = SmartMeterPlugScope.WholeSetupAc;

    [ObservableProperty]
    private string _smartMeterEndpoint = string.Empty;

    [ObservableProperty]
    private int _smartMeterPort = 1883;

    [ObservableProperty]
    private string _smartMeterTopicOrEntityId = string.Empty;

    [ObservableProperty]
    private string _smartMeterUsername = string.Empty;

    [ObservableProperty]
    private bool _smartMeterUseTls = true;

    [ObservableProperty]
    private int _smartMeterPollIntervalSeconds = 2;

    [ObservableProperty]
    private string _smartMeterSecretKey = "smartmeter-default";

    [ObservableProperty]
    private string _smartMeterStatusText = string.Empty;

    public bool ShowSmartMeterFields => SmartMeterEnabled;

    public bool ShowSmartMeterNetworkFields =>
        SmartMeterEnabled &&
        SelectedSmartMeterProvider is not (SmartMeterProviderType.UsbHidUps or SmartMeterProviderType.DigitalPsu);

    public bool ShowSmartMeterPortField =>
        SmartMeterEnabled &&
        SelectedSmartMeterProvider is SmartMeterProviderType.MqttGeneric or SmartMeterProviderType.EspHome or SmartMeterProviderType.ShellyGen2;

    public bool ShowSmartMeterTopicOrEntityField =>
        SmartMeterEnabled &&
        SelectedSmartMeterProvider is SmartMeterProviderType.MqttGeneric or SmartMeterProviderType.HomeAssistant;

    public bool ShowSmartMeterAuthFields =>
        SmartMeterEnabled &&
        SelectedSmartMeterProvider is SmartMeterProviderType.MqttGeneric or SmartMeterProviderType.HomeAssistant or SmartMeterProviderType.Tapo or SmartMeterProviderType.ShellyGen2;

    public bool ShowSmartMeterUsernameField =>
        SmartMeterEnabled &&
        SelectedSmartMeterProvider is SmartMeterProviderType.MqttGeneric or SmartMeterProviderType.Tapo;

    public string SmartMeterEndpointLabel => SelectedSmartMeterProvider switch
    {
        SmartMeterProviderType.HomeAssistant => _localization.IsVietnamese ? "Địa chỉ URL Home Assistant" : "Home Assistant URL",
        SmartMeterProviderType.MqttGeneric => _localization.IsVietnamese ? "Địa chỉ MQTT Broker (Host)" : "MQTT Broker Host",
        _ => _localization.IsVietnamese ? "Địa chỉ IP / Host thiết bị" : "Device IP / Host"
    };

    public string SmartMeterTopicOrEntityLabel => SelectedSmartMeterProvider == SmartMeterProviderType.HomeAssistant
        ? "Entity ID (sensor.*)"
        : "MQTT Topic";

    public string SmartMeterSecretLabel => SelectedSmartMeterProvider == SmartMeterProviderType.HomeAssistant
        ? "Bearer Token"
        : (_localization.IsVietnamese ? "Mật khẩu / API Token" : "Password / API Token");

    // 6. Nâng cao: Sampling, Retention, Calibration, Backup, Export, Diagnostics
    [ObservableProperty]
    private SamplingPolicy _selectedSamplingPolicy = SamplingPolicy.Sec1;

    [ObservableProperty]
    private int _rawRetentionDays = 7;

    [ObservableProperty]
    private int _minuteRetentionDays = 90;

    [ObservableProperty]
    private int _hourRetentionDays = 730;

    [ObservableProperty]
    private int _appRetentionDays = 30;

    [ObservableProperty]
    private double _externalMeasuredAcWatts = 120.0;

    [ObservableProperty]
    private string _selectedWorkload = "Work";

    [ObservableProperty]
    private int _calibrationSampleCount;

    [ObservableProperty]
    private string _calibrationStatusText = "Chưa hiệu chỉnh";

    [ObservableProperty]
    private string _collectorMode = "—";

    [ObservableProperty]
    private string _databasePath = WattScopePaths.ResolveDatabasePath();

    [ObservableProperty]
    private string _dbSizeText = "—";

    [ObservableProperty]
    private string _ipcLatencyText = "—";

    [ObservableProperty]
    private string _integrityStatusText = "—";

    [ObservableProperty]
    private ExportFormat _selectedExportFormat = ExportFormat.Csv;

    [ObservableProperty]
    private DateTime _exportFromDate = DateTime.Today.AddDays(-7);

    [ObservableProperty]
    private DateTime _exportToDate = DateTime.Today;

    [ObservableProperty]
    private string _saveStatus = string.Empty;

    [ObservableProperty]
    private string _advancedOperationMessage = string.Empty;

    // Dropdown option collections (12 critical groups styled & localized)
    public ObservableCollection<LabeledOption<string>> LanguageOptions { get; } = [];
    public ObservableCollection<LabeledOption<ThemePreference>> ThemeOptions { get; } = [];
    public ObservableCollection<LabeledOption<OperatingMode>> OperatingModeOptions { get; } = [];
    public ObservableCollection<LabeledOption<PsuPresetKind>> PsuPresetOptions { get; } = [];
    public ObservableCollection<LabeledOption<PsuEfficiencyTier>> PsuTierOptions { get; } = [];
    public ObservableCollection<LabeledOption<SamplingPolicy>> SamplingPolicyOptions { get; } = [];
    public ObservableCollection<LabeledOption<SmartMeterProviderType>> SmartMeterProviderOptions { get; } = [];
    public ObservableCollection<LabeledOption<SmartMeterPlugScope>> PlugScopeOptions { get; } = [];
    public ObservableCollection<LabeledOption<ExportFormat>> ExportFormatOptions { get; } = [];
    public ObservableCollection<LabeledOption<string>> WorkloadOptions { get; } = [];

    public ObservableCollection<CalibrationSample> PendingCalibrationSamples { get; } = [];
    public ObservableCollection<SensorCapabilityEntry> CapabilityMatrix { get; } = [];

    public SettingsViewModel(
        AppStateStore store,
        ThemeService themeService,
        LocalizationService localization,
        IpcPipeClient ipc,
        SqliteTelemetryDatabase database,
        AnalyticsQueryService analytics,
        ICalibrationService calibrationService,
        ReportExporter exporter,
        BackgroundHostLauncher hostLauncher)
    {
        _store = store;
        _themeService = themeService;
        _localization = localization;
        _ipc = ipc;
        _database = database;
        _analytics = analytics;
        _calibrationService = calibrationService;
        _exporter = exporter;
        _hostLauncher = hostLauncher;

        _store.SettingsUpdated += OnSettingsUpdated;
        _localization.LanguageChanged += OnLanguageChanged;

        RebuildLocalizedOptions();
        LoadFromSettings();
    }

    private void OnSettingsUpdated(object? sender, EventArgs e) => LoadFromSettings();

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        RebuildLocalizedOptions();
        NotifySmartMeterPropertyVisibility();
        UpdateCalibrationDisplay(_calibrationService.GetActiveProfile());
    }

    public async Task OnActivatedAsync()
    {
        LoadFromSettings();
        var dbProfile = await _database.GetActiveCalibrationProfileAsync();
        UpdateCalibrationDisplay(dbProfile ?? _calibrationService.GetActiveProfile());
        if (IsAdvancedMode)
        {
            await RefreshDiagnosticsAsync();
        }
    }

    private void RebuildLocalizedOptions()
    {
        bool vi = _localization.IsVietnamese;

        LanguageOptions.Clear();
        LanguageOptions.Add(new("vi-VN", "Tiếng Việt (vi-VN)"));
        LanguageOptions.Add(new("en-US", "English (en-US)"));

        ThemeOptions.Clear();
        foreach (var t in Enum.GetValues<ThemePreference>())
        {
            ThemeOptions.Add(new(t, _localization.LocalizeTheme(t)));
        }

        OperatingModeOptions.Clear();
        foreach (var m in Enum.GetValues<OperatingMode>())
        {
            OperatingModeOptions.Add(new(m, _localization.LocalizeOperatingMode(m)));
        }

        PsuPresetOptions.Clear();
        PsuPresetOptions.Add(new(PsuPresetKind.Generic450W, vi ? "Generic 450W (Mặc định ~72%)" : "Generic 450W (Default ~72%)"));
        PsuPresetOptions.Add(new(PsuPresetKind.Bronze550W, "550W 80 PLUS Bronze"));
        PsuPresetOptions.Add(new(PsuPresetKind.Gold650W, "650W 80 PLUS Gold"));
        PsuPresetOptions.Add(new(PsuPresetKind.Custom, vi ? "Tùy chỉnh thông số" : "Custom PSU"));

        PsuTierOptions.Clear();
        foreach (var tier in Enum.GetValues<PsuEfficiencyTier>())
        {
            PsuTierOptions.Add(new(tier, _localization.LocalizePsuTier(tier)));
        }

        SamplingPolicyOptions.Clear();
        foreach (var sp in Enum.GetValues<SamplingPolicy>())
        {
            SamplingPolicyOptions.Add(new(sp, _localization.LocalizeSamplingPolicy(sp)));
        }

        SmartMeterProviderOptions.Clear();
        foreach (var sm in Enum.GetValues<SmartMeterProviderType>())
        {
            SmartMeterProviderOptions.Add(new(sm, _localization.LocalizeSmartMeterProvider(sm)));
        }

        PlugScopeOptions.Clear();
        foreach (var ps in Enum.GetValues<SmartMeterPlugScope>())
        {
            PlugScopeOptions.Add(new(ps, _localization.LocalizePlugScope(ps)));
        }

        ExportFormatOptions.Clear();
        foreach (var ef in Enum.GetValues<ExportFormat>())
        {
            ExportFormatOptions.Add(new(ef, _localization.LocalizeExportFormat(ef)));
        }

        WorkloadOptions.Clear();
        foreach (var w in new[] { "Idle", "Light", "Work", "Gaming", "Render", "Custom" })
        {
            WorkloadOptions.Add(new(w, _localization.LocalizeWorkloadTag(w)));
        }
    }

    private void LoadFromSettings()
    {
        _isLoading = true;
        try
        {
            var s = _store.Settings;
            SelectedLanguage = s.Language;
            IsAdvancedMode = s.IsAdvancedMode;
            AutoStartService = s.AutoStartService || AutoStartManager.IsUserRunAutoStartEnabled();
            MinimizeToTray = s.MinimizeToTray;
            CloseUiFreesMemory = s.CloseUiFreesMemory;
            ShowMiniMonitor = s.ShowMiniMonitor;

            SelectedTheme = s.Theme;
            EnableWin11Mica = _themeService.EnableDwmBackdrop;
            ReduceMotion = s.ReduceMotion;
            ReduceMotionInFullscreenGame = s.ReduceMotionInFullscreenGame;

            var pm = s.PowerModel;
            SelectedOperatingMode = pm.OperatingMode;
            PsuModelName = pm.Psu.ModelName;
            PsuRatedWatts = pm.Psu.RatedWatts;
            SelectedPsuTier = pm.Psu.EfficiencyTier;
            SelectedPsuPreset = DetectPreset(pm.Psu);

            var sm = s.SmartMeter;
            SmartMeterEnabled = sm.Enabled;
            SelectedSmartMeterProvider = sm.ProviderType;
            SelectedPlugScope = sm.PlugScope;
            SmartMeterEndpoint = sm.Endpoint;
            SmartMeterPort = sm.Port;
            SmartMeterTopicOrEntityId = sm.TopicOrEntityId;
            SmartMeterUsername = sm.Username;
            SmartMeterUseTls = sm.UseTls;
            SmartMeterPollIntervalSeconds = sm.PollIntervalSeconds;
            SmartMeterSecretKey = string.IsNullOrWhiteSpace(sm.SecretKey) ? "smartmeter-default" : sm.SecretKey;

            SelectedSamplingPolicy = s.SamplingPolicy;
            RawRetentionDays = s.RawRetentionDays;
            MinuteRetentionDays = s.MinuteRetentionDays;
            HourRetentionDays = s.HourRetentionDays;
            AppRetentionDays = s.AppRetentionDays;

            // Enforce non-auto-switch invariant even on loaded settings if HardwareMeasurement has no connected meter
            EnforceMeasurementModeGuardrail(revertIfDisconnected: false);
            UpdateCalibrationDisplay(_calibrationService.GetActiveProfile());
            NotifySmartMeterPropertyVisibility();
        }
        finally
        {
            _isLoading = false;
        }
    }

    partial void OnSelectedOperatingModeChanged(OperatingMode value)
    {
        if (_isLoading || _isRevertingMode)
        {
            return;
        }
        EnforceMeasurementModeGuardrail(revertIfDisconnected: true);
    }

    partial void OnSelectedPsuPresetChanged(PsuPresetKind value)
    {
        if (_isLoading)
        {
            return;
        }

        switch (value)
        {
            case PsuPresetKind.Generic450W:
                PsuRatedWatts = 450.0;
                SelectedPsuTier = PsuEfficiencyTier.Uncertified;
                PsuModelName = "Generic 450W (Chưa hiệu chỉnh — giả định ~72%)";
                break;
            case PsuPresetKind.Bronze550W:
                PsuRatedWatts = 550.0;
                SelectedPsuTier = PsuEfficiencyTier.Bronze80Plus;
                PsuModelName = "550W 80 PLUS Bronze";
                break;
            case PsuPresetKind.Gold650W:
                PsuRatedWatts = 650.0;
                SelectedPsuTier = PsuEfficiencyTier.Gold80Plus;
                PsuModelName = "650W 80 PLUS Gold";
                break;
        }
    }

    partial void OnSmartMeterEnabledChanged(bool value)
    {
        NotifySmartMeterPropertyVisibility();
        if (!_isLoading && !value && SelectedOperatingMode == OperatingMode.HardwareMeasurement)
        {
            EnforceMeasurementModeGuardrail(revertIfDisconnected: true);
        }
    }

    partial void OnSelectedSmartMeterProviderChanged(SmartMeterProviderType value)
    {
        NotifySmartMeterPropertyVisibility();
    }

    private void NotifySmartMeterPropertyVisibility()
    {
        OnPropertyChanged(nameof(ShowSmartMeterFields));
        OnPropertyChanged(nameof(ShowSmartMeterNetworkFields));
        OnPropertyChanged(nameof(ShowSmartMeterPortField));
        OnPropertyChanged(nameof(ShowSmartMeterTopicOrEntityField));
        OnPropertyChanged(nameof(ShowSmartMeterAuthFields));
        OnPropertyChanged(nameof(ShowSmartMeterUsernameField));
        OnPropertyChanged(nameof(SmartMeterEndpointLabel));
        OnPropertyChanged(nameof(SmartMeterTopicOrEntityLabel));
        OnPropertyChanged(nameof(SmartMeterSecretLabel));
    }

    private bool HasConnectedOrConfiguredSmartMeter()
    {
        var snap = _store.CurrentSnapshot;
        bool hasLiveMeter = snap?.Breakdown.ComponentSamples.Any(s =>
            s.Category is ComponentCategory.SmartMeter or ComponentCategory.Ups &&
            s.Status == SensorStatus.Ok &&
            s.PowerWatts.HasValue) ?? false;

        if (hasLiveMeter)
        {
            return true;
        }

        if (!SmartMeterEnabled)
        {
            return false;
        }

        return SelectedSmartMeterProvider is SmartMeterProviderType.UsbHidUps or SmartMeterProviderType.DigitalPsu
            || !string.IsNullOrWhiteSpace(SmartMeterEndpoint);
    }

    private void EnforceMeasurementModeGuardrail(bool revertIfDisconnected)
    {
        bool vi = _localization.IsVietnamese;
        if (SelectedOperatingMode == OperatingMode.HardwareMeasurement && !HasConnectedOrConfiguredSmartMeter())
        {
            MeasurementModeWarning = vi
                ? "Chưa phát hiện thiết bị đo điện ngoài đang kết nối. Hệ thống giữ chế độ Ước tính phần mềm."
                : "No Smart Meter connected or configured. Staying on Software Estimation.";

            if (revertIfDisconnected)
            {
                _isRevertingMode = true;
                try
                {
                    SelectedOperatingMode = OperatingMode.SoftwareEstimation;
                }
                finally
                {
                    _isRevertingMode = false;
                }
            }
        }
        else
        {
            MeasurementModeWarning = string.Empty;
        }
    }

    private static PsuPresetKind DetectPreset(PsuConfig psu)
    {
        if (Math.Abs(psu.RatedWatts - 450.0) < 0.1 && psu.EfficiencyTier == PsuEfficiencyTier.Uncertified)
        {
            return PsuPresetKind.Generic450W;
        }
        if (Math.Abs(psu.RatedWatts - 550.0) < 0.1 && psu.EfficiencyTier == PsuEfficiencyTier.Bronze80Plus)
        {
            return PsuPresetKind.Bronze550W;
        }
        if (Math.Abs(psu.RatedWatts - 650.0) < 0.1 && psu.EfficiencyTier == PsuEfficiencyTier.Gold80Plus)
        {
            return PsuPresetKind.Gold650W;
        }
        return PsuPresetKind.Custom;
    }

    private void UpdateCalibrationDisplay(CalibrationProfile profile)
    {
        bool vi = _localization.IsVietnamese;
        CalibrationSampleCount = profile.SampleCount;
        if (!profile.IsCalibrated)
        {
            CalibrationStatusText = _localization.Get("Common.Uncalibrated");
            PsuCalibrationBadgeText = _localization.Get("Common.Uncalibrated");
        }
        else
        {
            CalibrationStatusText = vi
                ? $"Đã hiệu chỉnh ({profile.SampleCount} mẫu · sai số trung vị {profile.MedianErrorPercent:F1}%)"
                : $"Calibrated ({profile.SampleCount} samples · median error {profile.MedianErrorPercent:F1}%)";
            PsuCalibrationBadgeText = CalibrationStatusText;
        }
    }

    [RelayCommand]
    private async Task SaveSettingsAsync(string? smartMeterSecretValue)
    {
        bool vi = _localization.IsVietnamese;
        _themeService.EnableDwmBackdrop = EnableWin11Mica;

        // Guardrail: never save HardwareMeasurement without connected/configured Smart Meter
        var effectiveMode = SelectedOperatingMode;
        if (effectiveMode == OperatingMode.HardwareMeasurement && !HasConnectedOrConfiguredSmartMeter())
        {
            effectiveMode = OperatingMode.SoftwareEstimation;
            SelectedOperatingMode = effectiveMode;
            MeasurementModeWarning = vi
                ? "Chưa phát hiện thiết bị đo điện ngoài đang kết nối. Đã giữ chế độ Ước tính phần mềm."
                : "No Smart Meter connected or configured. Kept Software Estimation.";
        }

        // Apply Windows auto-start immediately
        var autoStartResult = AutoStartManager.SetAutoStart(
            AutoStartService,
            _hostLauncher.IsWindowsServiceActiveOrStarting(),
            vi);
        AutoStartNotice = autoStartResult.Notice ?? string.Empty;

        // Save Smart Meter secret via DPAPI IPC if supplied
        var secretKey = string.IsNullOrWhiteSpace(SmartMeterSecretKey) ? "smartmeter-default" : SmartMeterSecretKey.Trim();
        if (SmartMeterEnabled && !string.IsNullOrEmpty(smartMeterSecretValue))
        {
            try
            {
                bool secretOk = await _ipc.SaveSmartMeterSecretAsync(secretKey, smartMeterSecretValue);
                if (!secretOk)
                {
                    SmartMeterStatusText = vi
                        ? "Không thể gửi token qua dịch vụ nền (ngoại tuyến)."
                        : "Collector offline; could not store secret via IPC.";
                }
            }
            catch
            {
            }
        }

        var psuCfg = new PsuConfig
        {
            ModelName = string.IsNullOrWhiteSpace(PsuModelName)
                ? $"{PsuRatedWatts:F0}W {SelectedPsuTier}"
                : PsuModelName.Trim(),
            RatedWatts = Math.Clamp(PsuRatedWatts, 100.0, 3000.0),
            EfficiencyTier = SelectedPsuTier,
            IsUserConfigured = SelectedPsuPreset != PsuPresetKind.Generic450W || _store.Settings.PowerModel.Psu.IsUserConfigured
        };

        var smCfg = new SmartMeterConfig
        {
            Enabled = SmartMeterEnabled,
            ProviderType = SelectedSmartMeterProvider,
            PlugScope = SelectedPlugScope,
            Endpoint = SmartMeterEndpoint.Trim(),
            Port = Math.Clamp(SmartMeterPort, 1, 65535),
            TopicOrEntityId = SmartMeterTopicOrEntityId.Trim(),
            Username = SmartMeterUsername.Trim(),
            UseTls = SmartMeterUseTls,
            AllowAssumedPowerFactor = _store.Settings.SmartMeter.AllowAssumedPowerFactor,
            AssumedPowerFactor = _store.Settings.SmartMeter.AssumedPowerFactor,
            PollIntervalSeconds = Math.Clamp(SmartMeterPollIntervalSeconds, 1, 300),
            SecretKey = secretKey
        };

        var updated = _store.Settings with
        {
            Language = SelectedLanguage,
            IsAdvancedMode = IsAdvancedMode,
            AutoStartService = AutoStartService,
            MinimizeToTray = MinimizeToTray,
            CloseUiFreesMemory = CloseUiFreesMemory,
            ShowMiniMonitor = ShowMiniMonitor,
            Theme = SelectedTheme,
            ReduceMotion = ReduceMotion,
            ReduceMotionInFullscreenGame = ReduceMotionInFullscreenGame,
            SamplingPolicy = SelectedSamplingPolicy,
            RawRetentionDays = Math.Clamp(RawRetentionDays, 1, 90),
            MinuteRetentionDays = Math.Clamp(MinuteRetentionDays, 7, 365),
            HourRetentionDays = Math.Clamp(HourRetentionDays, 30, 3650),
            AppRetentionDays = Math.Clamp(AppRetentionDays, 1, 365),
            PowerModel = _store.Settings.PowerModel with
            {
                OperatingMode = effectiveMode,
                Psu = psuCfg
            },
            SmartMeter = smCfg
        };

        await _store.SaveAndReloadSettingsAsync(updated);
        await _store.SetSamplingPolicyAsync(SelectedSamplingPolicy);
        SaveStatus = vi ? "Đã lưu & áp dụng toàn bộ cài đặt." : "Settings saved & applied.";
    }

    [RelayCommand]
    private async Task SyncSmartMeterNowAsync()
    {
        bool ok = false;
        try
        {
            ok = await _ipc.SyncSmartMeterNowAsync();
        }
        catch
        {
        }

        SmartMeterStatusText = ok
            ? (_localization.IsVietnamese ? "Đã đồng bộ thiết bị đo thành công." : "Smart meter synced successfully.")
            : (_localization.IsVietnamese ? "Không thể kết nối thiết bị đo hoặc dịch vụ nền." : "Smart meter sync failed or collector offline.");
        await _store.PollOnceAsync();
    }

    [RelayCommand]
    private void CaptureCalibrationSample()
    {
        var snap = _store.CurrentSnapshot;
        if (snap is null || ExternalMeasuredAcWatts <= 0 || !double.IsFinite(ExternalMeasuredAcWatts))
        {
            AdvancedOperationMessage = _localization.IsVietnamese
                ? "Cần dữ liệu trực tiếp và công suất ổ cắm > 0 W."
                : "Requires live snapshot and external AC watts > 0.";
            return;
        }

        var sample = _calibrationService.ComputeCalibrationSample(snap.Breakdown, ExternalMeasuredAcWatts, SelectedWorkload);
        PendingCalibrationSamples.Add(sample);
        AdvancedOperationMessage = $"Captured {sample.WorkloadTag}: Est={sample.EstimatedPPcAcWatts:F1} W vs Ext={sample.ExternalPPcAcWatts:F1} W";
    }

    [RelayCommand]
    private async Task ApplyCalibrationAsync()
    {
        if (PendingCalibrationSamples.Count == 0)
        {
            AdvancedOperationMessage = _localization.IsVietnamese
                ? "Hãy ghi ít nhất 1 mẫu đo trước."
                : "Capture at least 1 calibration sample first.";
            return;
        }

        var current = await _database.GetActiveCalibrationProfileAsync() ?? _calibrationService.GetActiveProfile();
        var updated = _calibrationService.UpdateProfile(current, PendingCalibrationSamples.ToList());
        await _database.SaveCalibrationProfileAsync(updated);
        try { _ = await _ipc.ReloadConfigAsync(); } catch { }

        PendingCalibrationSamples.Clear();
        UpdateCalibrationDisplay(updated);
        AdvancedOperationMessage = $"Applied {updated.Version} ({updated.SampleCount} samples).";
    }

    [RelayCommand]
    private async Task RefreshDiagnosticsAsync()
    {
        try
        {
            var status = await _ipc.GetServiceStatusAsync();
            if (status is not null)
            {
                CollectorMode = status.Mode;
                DatabasePath = status.DatabasePath;
                DbSizeText = $"{status.DbSizeBytes / (1024.0 * 1024.0):F2} MB";
                IpcLatencyText = $"{_ipc.LastRoundtripMs:F2} ms";
            }
            else
            {
                CollectorMode = "Offline (Direct DB)";
                DatabasePath = _database.DatabasePath;
                DbSizeText = File.Exists(_database.DatabasePath)
                    ? $"{new FileInfo(_database.DatabasePath).Length / (1024.0 * 1024.0):F2} MB"
                    : "0 MB";
            }

            var caps = await _ipc.GetCapabilityMatrixAsync();
            if (caps.Count == 0 && _store.CurrentSnapshot is not null)
            {
                caps = _store.CurrentSnapshot.Capabilities;
            }

            CapabilityMatrix.Clear();
            foreach (var c in caps)
            {
                CapabilityMatrix.Add(c);
            }
        }
        catch (Exception ex)
        {
            AdvancedOperationMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task RunIntegrityCheckAsync()
    {
        try
        {
            DatabaseIntegrityReport? report = null;
            try
            {
                report = await _ipc.TriggerIntegrityCheckAsync();
            }
            catch
            {
            }

            report ??= await _database.RunIntegrityCheckAsync();
            IntegrityStatusText = $"{(report.Passed ? "PASS" : "FAIL")} · {report.Detail} ({WattScopeFormatter.FormatDateTime(report.CheckedUtc, _localization.CurrentLanguage)})";
        }
        catch (Exception ex)
        {
            IntegrityStatusText = $"Error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task HotBackupAsync()
    {
        var dlg = new SaveFileDialog
        {
            Filter = "SQLite Database (*.db)|*.db",
            FileName = $"wattscope-backup-{DateTime.Now:yyyyMMdd-HHmmss}.db"
        };
        if (dlg.ShowDialog() != true)
        {
            return;
        }

        try
        {
            bool ok = false;
            try { ok = await _ipc.ExportBackupAsync(dlg.FileName); } catch { }
            if (!ok)
            {
                await _database.BackupDatabaseAsync(dlg.FileName);
            }
            AdvancedOperationMessage = $"Backup completed: {dlg.FileName}";
        }
        catch (Exception ex)
        {
            AdvancedOperationMessage = $"Backup failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task RestoreBackupAsync()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "SQLite Database (*.db)|*.db",
            Title = "Select WattScope Backup Database"
        };
        if (dlg.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var report = await _database.RestoreDatabaseAsync(dlg.FileName);
            AdvancedOperationMessage = report.Passed
                ? $"Database restored: {report.Detail}"
                : $"Restore rejected: {report.Detail}";
            try { _ = await _ipc.ReloadConfigAsync(); } catch { }
            await RefreshDiagnosticsAsync();
        }
        catch (Exception ex)
        {
            AdvancedOperationMessage = $"Restore failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportReportAsync()
    {
        var (ext, filter) = SelectedExportFormat switch
        {
            ExportFormat.Csv => (".csv", "CSV UTF-8 (*.csv)|*.csv"),
            ExportFormat.Json => (".json", "JSON (*.json)|*.json"),
            ExportFormat.ExcelXlsx => (".xlsx", "Excel Workbook (*.xlsx)|*.xlsx"),
            ExportFormat.Pdf => (".pdf", "PDF Report (*.pdf)|*.pdf"),
            _ => (".csv", "CSV (*.csv)|*.csv")
        };

        var dlg = new SaveFileDialog
        {
            Filter = filter,
            FileName = $"wattscope-report-{DateTime.Now:yyyyMMdd}{ext}"
        };
        if (dlg.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var fromUtc = new DateTimeOffset(ExportFromDate.Date, TimeSpan.FromHours(7)).ToUniversalTime();
            var toUtc = new DateTimeOffset(ExportToDate.Date.AddDays(1).AddTicks(-1), TimeSpan.FromHours(7)).ToUniversalTime();
            var report = await _analytics.GetCustomRangeReportAsync(fromUtc, toUtc, _store.Settings);

            await _exporter.ExportAsync(new ExportRequest
            {
                Format = SelectedExportFormat,
                OutputPath = dlg.FileName,
                FromUtc = fromUtc,
                ToUtc = toUtc,
                Language = _store.Settings.Language,
                IncludeApps = true,
                IncludeBilling = true,
                IncludeComponents = true,
                Schedule = _store.ActiveTariff
            }, report);

            AdvancedOperationMessage = $"Exported {SelectedExportFormat} → {dlg.FileName}";
        }
        catch (Exception ex)
        {
            AdvancedOperationMessage = $"Export failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void CloseUiKeepBackground()
    {
        if (System.Windows.Application.Current is App app)
        {
            app.RequestUnloadMainWindow();
        }
    }

    [RelayCommand]
    private void ExitUiKeepBackground()
    {
        if (System.Windows.Application.Current is App app)
        {
            app.RequestExitKeepBackground();
        }
    }

    [RelayCommand]
    private async Task StopMonitoringAndExitAsync()
    {
        if (System.Windows.Application.Current is App app)
        {
            app.RequestStopMonitoringAndExit();
            return;
        }

        await _store.StopMonitoringServiceAsync();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _store.SettingsUpdated -= OnSettingsUpdated;
        _localization.LanguageChanged -= OnLanguageChanged;
    }
}
