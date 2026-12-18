using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.PowerEstimator;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class PowerFlowViewModel : ObservableObject
{
    private readonly AppStateStore _store;
    private readonly ICalibrationService _calibrationService;
    private readonly ThemeService _theme;

    [ObservableProperty]
    private double _pDcWatts;

    [ObservableProperty]
    private double _pPsuLossWatts;

    [ObservableProperty]
    private double _pPcAcWatts;

    [ObservableProperty]
    private double _pMonitorsWatts;

    [ObservableProperty]
    private double _pExternalWatts;

    [ObservableProperty]
    private double _pTotalWatts;

    [ObservableProperty]
    private double _psuEfficiency;

    [ObservableProperty]
    private double _psuLoadFraction;

    [ObservableProperty]
    private OperatingMode _selectedOperatingMode = OperatingMode.SoftwareEstimation;

    [ObservableProperty]
    private PsuEfficiencyTier _selectedPsuTier = PsuEfficiencyTier.Bronze80Plus;

    [ObservableProperty]
    private double _psuRatedWatts = 550.0;

    [ObservableProperty]
    private string _psuModelName = "Generic 550W 80 PLUS Bronze (Uncalibrated Default)";

    [ObservableProperty]
    private IReadOnlyList<PsuCurvePoint> _curvePoints = Array.Empty<PsuCurvePoint>();

    [ObservableProperty]
    private bool _isDarkTheme = true;

    [ObservableProperty]
    private string _saveStatus = string.Empty;

    public IReadOnlyList<OperatingMode> OperatingModes { get; } = Enum.GetValues<OperatingMode>();
    public IReadOnlyList<PsuEfficiencyTier> PsuTiers { get; } = Enum.GetValues<PsuEfficiencyTier>();

    public ObservableCollection<string> ExcludedSensorIds { get; } = [];
    public ObservableCollection<string> DeduplicationNotes { get; } = [];

    public PowerFlowViewModel(AppStateStore store, ICalibrationService calibrationService, ThemeService theme)
    {
        _store = store;
        _calibrationService = calibrationService;
        _theme = theme;
        IsDarkTheme = theme.IsDarkActive;

        LoadFromSettings();
        RefreshSnapshot();

        _store.SnapshotUpdated += (_, _) => RefreshSnapshot();
        _store.SettingsUpdated += (_, _) => LoadFromSettings();
        _theme.ThemeOrMotionChanged += (_, _) => IsDarkTheme = _theme.IsDarkActive;
    }

    partial void OnSelectedPsuTierChanged(PsuEfficiencyTier value) => UpdatePreviewCurve();
    partial void OnPsuRatedWattsChanged(double value) => UpdatePreviewCurve();

    private void LoadFromSettings()
    {
        var pm = _store.Settings.PowerModel;
        SelectedOperatingMode = pm.OperatingMode;
        SelectedPsuTier = pm.Psu.EfficiencyTier;
        PsuRatedWatts = pm.Psu.RatedWatts;
        PsuModelName = pm.Psu.ModelName;
        UpdatePreviewCurve();
    }

    private void UpdatePreviewCurve()
    {
        var previewCfg = new PsuConfig
        {
            ModelName = PsuModelName,
            RatedWatts = PsuRatedWatts,
            EfficiencyTier = SelectedPsuTier,
            IsUserConfigured = true
        };
        CurvePoints = PsuEfficiencyModel.GetCurvePoints(previewCfg, _calibrationService.GetActiveProfile());
    }

    private void RefreshSnapshot()
    {
        var snap = _store.CurrentSnapshot;
        if (snap is null)
        {
            return;
        }

        var b = snap.Breakdown;
        PDcWatts = b.PDcWatts;
        PPsuLossWatts = b.PPsuLossWatts;
        PPcAcWatts = b.PPcAcWatts;
        PMonitorsWatts = b.PMonitorsWatts;
        PExternalWatts = b.PExternalWatts;
        PTotalWatts = b.PTotalWatts;
        PsuEfficiency = b.PsuEfficiency;
        PsuLoadFraction = b.PsuLoadFraction;

        ExcludedSensorIds.Clear();
        foreach (var id in b.ExcludedSensorIds)
        {
            ExcludedSensorIds.Add(id);
        }

        DeduplicationNotes.Clear();
        foreach (var note in b.DeduplicationNotes)
        {
            DeduplicationNotes.Add(note);
        }
    }

    [RelayCommand]
    private async Task ApplyPowerConfigAsync()
    {
        var psuCfg = new PsuConfig
        {
            ModelName = string.IsNullOrWhiteSpace(PsuModelName) ? $"{PsuRatedWatts:F0}W {SelectedPsuTier}" : PsuModelName.Trim(),
            RatedWatts = Math.Clamp(PsuRatedWatts, 100.0, 3000.0),
            EfficiencyTier = SelectedPsuTier,
            IsUserConfigured = true
        };

        var updated = _store.Settings with
        {
            PowerModel = _store.Settings.PowerModel with
            {
                OperatingMode = SelectedOperatingMode,
                Psu = psuCfg
            }
        };

        await _store.SaveAndReloadSettingsAsync(updated);
        SaveStatus = "Power mode & PSU profile applied.";
    }
}
