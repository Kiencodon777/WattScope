using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Core.Enums;
using WattScope.Core.Models;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class SmartMetersViewModel : ObservableObject
{
    private readonly AppStateStore _store;
    private readonly IpcPipeClient _ipc;

    [ObservableProperty]
    private bool _enabled;

    [ObservableProperty]
    private SmartMeterProviderType _selectedProvider = SmartMeterProviderType.MqttGeneric;

    [ObservableProperty]
    private SmartMeterPlugScope _selectedPlugScope = SmartMeterPlugScope.WholeSetupAc;

    [ObservableProperty]
    private string _endpoint = string.Empty;

    [ObservableProperty]
    private int _port = 1883;

    [ObservableProperty]
    private string _topicOrEntityId = string.Empty;

    [ObservableProperty]
    private string _username = string.Empty;

    [ObservableProperty]
    private bool _useTls = true;

    [ObservableProperty]
    private bool _allowAssumedPowerFactor = true;

    [ObservableProperty]
    private double _assumedPowerFactor = 0.90;

    [ObservableProperty]
    private int _pollIntervalSeconds = 2;

    [ObservableProperty]
    private string _secretKey = "smartmeter-default";

    [ObservableProperty]
    private string _liveWattsText = "— W";

    [ObservableProperty]
    private string _liveVaText = "— VA";

    [ObservableProperty]
    private string _livePfText = "— PF";

    [ObservableProperty]
    private string _liveCumulativeWhText = "— Wh";

    [ObservableProperty]
    private string _meterStatusText = "Not configured";

    [ObservableProperty]
    private string _actionMessage = string.Empty;

    public IReadOnlyList<SmartMeterProviderType> ProviderTypes { get; } = Enum.GetValues<SmartMeterProviderType>();
    public IReadOnlyList<SmartMeterPlugScope> PlugScopes { get; } = Enum.GetValues<SmartMeterPlugScope>();

    public SmartMetersViewModel(AppStateStore store, IpcPipeClient ipc)
    {
        _store = store;
        _ipc = ipc;
        LoadFromSettings();
        _store.SettingsUpdated += (_, _) => LoadFromSettings();
        _store.SnapshotUpdated += (_, _) => RefreshLiveReadout();
    }

    private void LoadFromSettings()
    {
        var sm = _store.Settings.SmartMeter;
        Enabled = sm.Enabled;
        SelectedProvider = sm.ProviderType;
        SelectedPlugScope = sm.PlugScope;
        Endpoint = sm.Endpoint;
        Port = sm.Port;
        TopicOrEntityId = sm.TopicOrEntityId;
        Username = sm.Username;
        UseTls = sm.UseTls;
        AllowAssumedPowerFactor = sm.AllowAssumedPowerFactor;
        AssumedPowerFactor = sm.AssumedPowerFactor;
        PollIntervalSeconds = sm.PollIntervalSeconds;
        SecretKey = string.IsNullOrWhiteSpace(sm.SecretKey) ? "smartmeter-default" : sm.SecretKey;
    }

    private void RefreshLiveReadout()
    {
        var snap = _store.CurrentSnapshot;
        if (snap is null)
        {
            return;
        }

        var meter = snap.Breakdown.ComponentSamples.FirstOrDefault(s =>
            s.Category is ComponentCategory.SmartMeter or ComponentCategory.Ups);
        if (meter is null)
        {
            MeterStatusText = Enabled ? "Waiting for smart meter poll..." : "Smart meter disabled";
            return;
        }

        LiveWattsText = meter.PowerWatts.HasValue ? $"{meter.PowerWatts.Value:F1} W" : "— W";
        LiveVaText = meter.ApparentPowerVa.HasValue ? $"{meter.ApparentPowerVa.Value:F1} VA" : "— VA";
        LivePfText = meter.PowerFactor.HasValue ? $"{meter.PowerFactor.Value:F2}" : "—";
        LiveCumulativeWhText = meter.CumulativeEnergyWh.HasValue ? $"{meter.CumulativeEnergyWh.Value:F2} Wh" : "— Wh";
        MeterStatusText = $"{meter.Provider} · {meter.Status} ({meter.MeasurementType})";
    }

    [RelayCommand]
    private async Task SaveSmartMeterConfigAsync(string? secretValue)
    {
        var key = string.IsNullOrWhiteSpace(SecretKey) ? "smartmeter-default" : SecretKey.Trim();

        if (!string.IsNullOrEmpty(secretValue))
        {
            bool secretOk = await _ipc.SaveSmartMeterSecretAsync(key, secretValue);
            if (!secretOk)
            {
                ActionMessage = "Warning: Collector offline; could not send secret via IPC pipe.";
            }
        }

        var smConfig = new SmartMeterConfig
        {
            Enabled = Enabled,
            ProviderType = SelectedProvider,
            PlugScope = SelectedPlugScope,
            Endpoint = Endpoint.Trim(),
            Port = Math.Clamp(Port, 1, 65535),
            TopicOrEntityId = TopicOrEntityId.Trim(),
            Username = Username.Trim(),
            UseTls = UseTls,
            AllowAssumedPowerFactor = AllowAssumedPowerFactor,
            AssumedPowerFactor = Math.Clamp(AssumedPowerFactor, 0.10, 1.00),
            PollIntervalSeconds = Math.Clamp(PollIntervalSeconds, 1, 300),
            SecretKey = key
        };

        var updated = _store.Settings with
        {
            SmartMeter = smConfig,
            PowerModel = _store.Settings.PowerModel with
            {
                AllowAssumedPowerFactor = AllowAssumedPowerFactor,
                AssumedPowerFactor = Math.Clamp(AssumedPowerFactor, 0.10, 1.00)
            }
        };

        await _store.SaveAndReloadSettingsAsync(updated);
        ActionMessage = "Smart Meter config saved & reloaded (secret encrypted via IPC).";
    }

    [RelayCommand]
    private async Task SyncNowAsync()
    {
        bool ok = await _ipc.SyncSmartMeterNowAsync();
        ActionMessage = ok ? "Smart meter polled successfully." : "Smart meter sync failed or collector offline.";
        await _store.PollOnceAsync();
    }
}
