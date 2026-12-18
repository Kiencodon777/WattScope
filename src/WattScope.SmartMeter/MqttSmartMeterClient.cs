using System.Text;
using MQTTnet;
using MQTTnet.Client;
using WattScope.Core.Enums;
using WattScope.Core.Models;

namespace WattScope.SmartMeter;

public sealed class MqttSmartMeterClient : SmartMeterClientBase, IAsyncDisposable, IDisposable
{
    private readonly ISmartMeterSecretStore _secretStore;
    private readonly SemaphoreSlim _connGate = new(1, 1);
    private readonly object _payloadLock = new();

    private IMqttClient? _client;
    private string? _activeSignature;
    private string? _latestPayload;
    private DateTimeOffset _latestPayloadUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public override SmartMeterProviderType ProviderType => SmartMeterProviderType.MqttGeneric;

    public MqttSmartMeterClient(ISmartMeterSecretStore secretStore)
    {
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
    }

    public override async Task<TelemetrySample> PollAsync(SmartMeterConfig config, CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(MqttSmartMeterClient));
        }

        if (string.IsNullOrWhiteSpace(config.Endpoint) || string.IsNullOrWhiteSpace(config.TopicOrEntityId))
        {
            return BuildUnavailableSample(
                config,
                "MQTT",
                "mqtt:unconfigured",
                "MQTT Smart Meter",
                SensorStatus.Disconnected,
                "MQTT broker endpoint or topic is not configured.");
        }

        var (host, port) = ParseHostPort(config.Endpoint, config.Port > 0 ? config.Port : (config.UseTls ? 8883 : 1883));
        var topic = config.TopicOrEntityId.Trim();
        var deviceId = $"mqtt:{host}:{port}:{topic}";

        try
        {
            await EnsureConnectedAndSubscribedAsync(config, host, port, topic, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return BuildUnavailableSample(
                config,
                "MQTT",
                deviceId,
                $"MQTT ({topic})",
                SensorStatus.Disconnected,
                $"MQTT connection/subscription failed: {ex.Message}");
        }

        string? payloadSnapshot;
        DateTimeOffset payloadUtc;
        lock (_payloadLock)
        {
            payloadSnapshot = _latestPayload;
            payloadUtc = _latestPayloadUtc;
        }

        if (string.IsNullOrWhiteSpace(payloadSnapshot))
        {
            return BuildUnavailableSample(
                config,
                "MQTT",
                deviceId,
                $"MQTT ({topic})",
                SensorStatus.Stale,
                $"Connected to MQTT broker {host}:{port} and subscribed to '{topic}'; awaiting first message.");
        }

        var staleThreshold = TimeSpan.FromSeconds(Math.Max(15, config.PollIntervalSeconds * 5));
        var age = DateTimeOffset.UtcNow - payloadUtc;
        if (age > staleThreshold)
        {
            return BuildUnavailableSample(
                config,
                "MQTT",
                deviceId,
                $"MQTT ({topic})",
                SensorStatus.Stale,
                $"Last MQTT message on '{topic}' is stale ({age.TotalSeconds:F0}s old).",
                payloadUtc);
        }

        var parsed = SmartMeterPayloadParser.ParseGenericPayload(payloadSnapshot);
        var sample = BuildSampleFromQuantities(
            config,
            "MQTT",
            deviceId,
            $"MQTT ({topic})",
            parsed.Watts,
            parsed.ApparentVa,
            parsed.PowerFactor,
            parsed.Voltage,
            parsed.Current,
            parsed.EnergyWh,
            payloadUtc);

        return sample with { SampleAge = age };
    }

    private async Task EnsureConnectedAndSubscribedAsync(
        SmartMeterConfig config,
        string host,
        int port,
        string topic,
        CancellationToken cancellationToken)
    {
        var signature = $"{host}:{port}|{topic}|{config.Username}|{config.UseTls}|{config.SecretKey}";

        await _connGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_client is not null && _client.IsConnected && string.Equals(_activeSignature, signature, StringComparison.Ordinal))
            {
                return;
            }

            if (_client is not null)
            {
                try { await _client.DisconnectAsync(cancellationToken: CancellationToken.None).ConfigureAwait(false); } catch { }
                _client.Dispose();
                _client = null;
            }

            lock (_payloadLock)
            {
                _latestPayload = null;
                _latestPayloadUtc = DateTimeOffset.MinValue;
            }

            var factory = new MqttFactory();
            var client = factory.CreateMqttClient();
            client.ApplicationMessageReceivedAsync += e =>
            {
                var segment = e.ApplicationMessage.PayloadSegment;
                var text = segment.Array is null
                    ? string.Empty
                    : Encoding.UTF8.GetString(segment.Array, segment.Offset, segment.Count);
                lock (_payloadLock)
                {
                    _latestPayload = text;
                    _latestPayloadUtc = DateTimeOffset.UtcNow;
                }
                return Task.CompletedTask;
            };

            var secret = _secretStore.LoadSecret(config.SecretKey);
            var optionsBuilder = new MqttClientOptionsBuilder()
                .WithTcpServer(host, port)
                .WithClientId($"wattscope-{Environment.MachineName}-{Guid.NewGuid():N}"[..Math.Min(32, 20 + Environment.MachineName.Length)])
                .WithCleanSession(true)
                .WithTimeout(TimeSpan.FromSeconds(5));

            if (!string.IsNullOrWhiteSpace(config.Username) || !string.IsNullOrEmpty(secret))
            {
                optionsBuilder.WithCredentials(config.Username ?? string.Empty, secret ?? string.Empty);
            }

            if (config.UseTls)
            {
                optionsBuilder.WithTlsOptions(tls => tls.UseTls());
            }

            await client.ConnectAsync(optionsBuilder.Build(), cancellationToken).ConfigureAwait(false);

            var subOptions = new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(f => f.WithTopic(topic))
                .Build();
            await client.SubscribeAsync(subOptions, cancellationToken).ConfigureAwait(false);

            _client = client;
            _activeSignature = signature;
        }
        finally
        {
            _connGate.Release();
        }
    }

    private static (string Host, int Port) ParseHostPort(string endpoint, int fallbackPort)
    {
        var raw = endpoint.Trim();
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return (uri.Host, uri.Port > 0 ? uri.Port : fallbackPort);
        }

        var colonIdx = raw.LastIndexOf(':');
        if (colonIdx > 0 && int.TryParse(raw[(colonIdx + 1)..], out var parsedPort))
        {
            return (raw[..colonIdx], parsedPort);
        }

        return (raw, fallbackPort);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client?.Dispose();
        _connGate.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_client is not null)
        {
            try { await _client.DisconnectAsync().ConfigureAwait(false); } catch { }
            _client.Dispose();
        }
        _connGate.Dispose();
    }
}
