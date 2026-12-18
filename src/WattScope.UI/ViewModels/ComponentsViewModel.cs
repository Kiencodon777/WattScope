using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Core.Models;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class ComponentsViewModel : ObservableObject
{
    private readonly AppStateStore _store;

    [ObservableProperty]
    private string _newMonitorId = string.Empty;

    [ObservableProperty]
    private string _newMonitorName = string.Empty;

    [ObservableProperty]
    private double _newMonitorMinWatts = 12.0;

    [ObservableProperty]
    private double _newMonitorMaxWatts = 38.0;

    [ObservableProperty]
    private double _newMonitorStandbyWatts = 0.5;

    [ObservableProperty]
    private bool _newMonitorUseDdcCi = true;

    [ObservableProperty]
    private string _newExternalName = string.Empty;

    [ObservableProperty]
    private double _newExternalWatts = 10.0;

    [ObservableProperty]
    private string _newExternalCategory = "External";

    [ObservableProperty]
    private bool _newExternalAlwaysOn;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public ObservableCollection<TelemetrySample> ComponentSamples { get; } = [];
    public ObservableCollection<MonitorConfig> Monitors { get; } = [];
    public ObservableCollection<ExternalDeviceConfig> ExternalDevices { get; } = [];

    public ComponentsViewModel(AppStateStore store)
    {
        _store = store;
        _store.SnapshotUpdated += (_, _) => RefreshSamples();
        _store.SettingsUpdated += (_, _) => LoadConfigs();
        LoadConfigs();
        RefreshSamples();
    }

    private void LoadConfigs()
    {
        Monitors.Clear();
        foreach (var m in _store.Settings.PowerModel.Monitors)
        {
            Monitors.Add(m);
        }

        ExternalDevices.Clear();
        foreach (var d in _store.Settings.PowerModel.ExternalDevices)
        {
            ExternalDevices.Add(d);
        }
    }

    private void RefreshSamples()
    {
        var snap = _store.CurrentSnapshot;
        if (snap is null)
        {
            return;
        }

        ComponentSamples.Clear();
        foreach (var s in snap.Breakdown.ComponentSamples)
        {
            ComponentSamples.Add(s);
        }
    }

    [RelayCommand]
    private async Task AddOrUpdateMonitorAsync()
    {
        if (string.IsNullOrWhiteSpace(NewMonitorName))
        {
            StatusMessage = "Monitor name is required.";
            return;
        }

        var id = string.IsNullOrWhiteSpace(NewMonitorId)
            ? $"mon-{Guid.NewGuid():N}"[..12]
            : NewMonitorId.Trim();

        var list = Monitors.Where(m => !string.Equals(m.MonitorId, id, StringComparison.OrdinalIgnoreCase)).ToList();
        list.Add(new MonitorConfig
        {
            MonitorId = id,
            Name = NewMonitorName.Trim(),
            MinWatts = Math.Max(0, NewMonitorMinWatts),
            MaxWatts = Math.Max(NewMonitorMinWatts, NewMonitorMaxWatts),
            StandbyWatts = Math.Max(0, NewMonitorStandbyWatts),
            UseDdcCi = NewMonitorUseDdcCi,
            IsUserCalibrated = true
        });

        var updated = _store.Settings with
        {
            PowerModel = _store.Settings.PowerModel with { Monitors = list }
        };
        await _store.SaveAndReloadSettingsAsync(updated);
        LoadConfigs();
        NewMonitorId = string.Empty;
        NewMonitorName = string.Empty;
        StatusMessage = "Monitor profile saved & reloaded.";
    }

    [RelayCommand]
    private async Task DeleteMonitorAsync(MonitorConfig? item)
    {
        if (item is null)
        {
            return;
        }

        var list = Monitors.Where(m => m.MonitorId != item.MonitorId).ToList();
        var updated = _store.Settings with
        {
            PowerModel = _store.Settings.PowerModel with { Monitors = list }
        };
        await _store.SaveAndReloadSettingsAsync(updated);
        LoadConfigs();
        StatusMessage = $"Removed monitor '{item.Name}'.";
    }

    [RelayCommand]
    private async Task AddExternalDeviceAsync()
    {
        if (string.IsNullOrWhiteSpace(NewExternalName))
        {
            StatusMessage = "External device name is required.";
            return;
        }

        var list = ExternalDevices.ToList();
        list.Add(new ExternalDeviceConfig
        {
            DeviceId = $"ext-{Guid.NewGuid():N}"[..12],
            Name = NewExternalName.Trim(),
            Watts = Math.Max(0, NewExternalWatts),
            IsAlwaysOn = NewExternalAlwaysOn,
            Enabled = true,
            CategoryLabel = string.IsNullOrWhiteSpace(NewExternalCategory) ? "External" : NewExternalCategory.Trim()
        });

        var updated = _store.Settings with
        {
            PowerModel = _store.Settings.PowerModel with { ExternalDevices = list }
        };
        await _store.SaveAndReloadSettingsAsync(updated);
        LoadConfigs();
        NewExternalName = string.Empty;
        StatusMessage = "External device saved & reloaded.";
    }

    [RelayCommand]
    private async Task DeleteExternalDeviceAsync(ExternalDeviceConfig? item)
    {
        if (item is null)
        {
            return;
        }

        var list = ExternalDevices.Where(d => d.DeviceId != item.DeviceId).ToList();
        var updated = _store.Settings with
        {
            PowerModel = _store.Settings.PowerModel with { ExternalDevices = list }
        };
        await _store.SaveAndReloadSettingsAsync(updated);
        LoadConfigs();
        StatusMessage = $"Removed external device '{item.Name}'.";
    }
}
