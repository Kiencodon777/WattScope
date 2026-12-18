using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.SmartMeter;

public sealed class SmartMeterClientFactory : IAsyncDisposable, IDisposable
{
    private readonly ISmartMeterSecretStore _secretStore;
    private readonly Dictionary<SmartMeterProviderType, ISmartMeterClient> _clients;
    private bool _disposed;

    public ISmartMeterSecretStore SecretStore => _secretStore;

    public SmartMeterClientFactory(ISmartMeterSecretStore? secretStore = null, HttpClient? sharedHttpClient = null)
    {
        _secretStore = secretStore ?? new CrossSessionSecretStore();
        _clients = new Dictionary<SmartMeterProviderType, ISmartMeterClient>
        {
            [SmartMeterProviderType.MqttGeneric] = new MqttSmartMeterClient(_secretStore),
            [SmartMeterProviderType.HomeAssistant] = new HomeAssistantSmartMeterClient(_secretStore, sharedHttpClient),
            [SmartMeterProviderType.ShellyGen2] = new ShellySmartMeterClient(_secretStore, sharedHttpClient),
            [SmartMeterProviderType.EspHome] = new EspHomeSmartMeterClient(_secretStore, sharedHttpClient),
            [SmartMeterProviderType.Tapo] = new TapoSmartMeterClient(_secretStore, sharedHttpClient),
            [SmartMeterProviderType.UsbHidUps] = new UsbHidUpsSmartMeterClient(SmartMeterProviderType.UsbHidUps),
            [SmartMeterProviderType.DigitalPsu] = new UsbHidUpsSmartMeterClient(SmartMeterProviderType.DigitalPsu)
        };
    }

    public ISmartMeterClient GetClient(SmartMeterProviderType providerType)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(SmartMeterClientFactory));
        }

        if (_clients.TryGetValue(providerType, out var client))
        {
            return client;
        }

        throw new NotSupportedException($"Smart meter provider '{providerType}' is not supported.");
    }

    public async Task<TelemetrySample?> PollIfEnabledAsync(SmartMeterConfig config, CancellationToken cancellationToken = default)
    {
        if (!config.Enabled)
        {
            return null;
        }

        var client = GetClient(config.ProviderType);
        return await client.PollAsync(config, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var client in _clients.Values)
        {
            if (client is IDisposable d)
            {
                d.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var client in _clients.Values)
        {
            if (client is IAsyncDisposable ad)
            {
                await ad.DisposeAsync().ConfigureAwait(false);
            }
            else if (client is IDisposable d)
            {
                d.Dispose();
            }
        }
    }
}
