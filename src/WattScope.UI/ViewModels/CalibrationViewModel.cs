using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.Database;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed record WorkloadFactorRow(string Workload, double ScaleFactor);

public sealed partial class CalibrationViewModel : ObservableObject, IPageActivatable
{
    private readonly AppStateStore _store;
    private readonly IpcPipeClient _ipc;
    private readonly ICalibrationService _calibrationService;
    private readonly SqliteTelemetryDatabase _database;

    [ObservableProperty]
    private double _externalMeasuredAcWatts = 120.0;

    [ObservableProperty]
    private string _selectedWorkload = "Work";

    [ObservableProperty]
    private string _profileVersion = "uncalibrated-v1";

    [ObservableProperty]
    private int _sampleCount;

    [ObservableProperty]
    private double _medianErrorPercent;

    [ObservableProperty]
    private string _profileNotes = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public IReadOnlyList<string> StandardWorkloads { get; } = ["Idle", "Light", "Work", "Gaming", "Render", "Custom"];
    public ObservableCollection<CalibrationSample> PendingSamples { get; } = [];
    public ObservableCollection<WorkloadFactorRow> WorkloadFactors { get; } = [];
    public ObservableCollection<PsuCurvePoint> CalibratedCurvePoints { get; } = [];

    public CalibrationViewModel(
        AppStateStore store,
        IpcPipeClient ipc,
        ICalibrationService calibrationService,
        SqliteTelemetryDatabase database)
    {
        _store = store;
        _ipc = ipc;
        _calibrationService = calibrationService;
        _database = database;
        LoadProfileDisplay(_calibrationService.GetActiveProfile());
    }

    public async Task OnActivatedAsync()
    {
        var dbProfile = await _database.GetActiveCalibrationProfileAsync();
        if (dbProfile is not null)
        {
            LoadProfileDisplay(dbProfile);
        }
    }

    [RelayCommand]
    private void CaptureSample()
    {
        var snap = _store.CurrentSnapshot;
        if (snap is null)
        {
            StatusMessage = "Live snapshot unavailable; wait for collector.";
            return;
        }

        if (ExternalMeasuredAcWatts <= 0 || !double.IsFinite(ExternalMeasuredAcWatts))
        {
            StatusMessage = "External measured AC watts must be > 0.";
            return;
        }

        var sample = _calibrationService.ComputeCalibrationSample(snap.Breakdown, ExternalMeasuredAcWatts, SelectedWorkload);
        PendingSamples.Add(sample);
        StatusMessage = $"Captured {sample.WorkloadTag}: Est={sample.EstimatedPPcAcWatts:F1} W vs Ext={sample.ExternalPPcAcWatts:F1} W (η={sample.EffectivePsuEfficiency:F3})";
    }

    [RelayCommand]
    private async Task ApplyCalibrationAsync()
    {
        if (PendingSamples.Count == 0)
        {
            StatusMessage = "Capture at least 1 external/internal calibration pair first.";
            return;
        }

        var current = await _database.GetActiveCalibrationProfileAsync() ?? _calibrationService.GetActiveProfile();
        var updated = _calibrationService.UpdateProfile(current, PendingSamples.ToList());
        await _database.SaveCalibrationProfileAsync(updated);
        _ = await _ipc.ReloadConfigAsync();

        PendingSamples.Clear();
        LoadProfileDisplay(updated);
        StatusMessage = $"Applied calibration {updated.Version} ({updated.SampleCount} total samples).";
    }

    private void LoadProfileDisplay(CalibrationProfile profile)
    {
        ProfileVersion = profile.Version;
        SampleCount = profile.SampleCount;
        MedianErrorPercent = profile.MedianErrorPercent;
        ProfileNotes = profile.Notes;

        WorkloadFactors.Clear();
        foreach (var kv in profile.WorkloadScaleFactors.OrderBy(k => k.Key))
        {
            WorkloadFactors.Add(new WorkloadFactorRow(kv.Key, kv.Value));
        }

        CalibratedCurvePoints.Clear();
        foreach (var pt in profile.CalibratedPsuCurve)
        {
            CalibratedCurvePoints.Add(pt);
        }
    }
}
