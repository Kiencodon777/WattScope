using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using WattScope.Core.Enums;
using WattScope.Core.Models;

namespace WattScope.SmartMeter;

public sealed class HomeAssistantSmartMeterClient : SmartMeterClientBase
{
    private readonly ISmartMeterSecretStore _secretStore;
    private readonly HttpClient _http;

    public override SmartMeterProviderType ProviderType => SmartMeterProviderType.HomeAssistant;

    public HomeAssistantSmartMeterClient(ISmartMeterSecretStore secretStore, HttpClient? httpClient = null)
    {
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    }

    public override async Task<TelemetrySample> PollAsync(SmartMeterConfig config, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(config.Endpoint) || string.IsNullOrWhiteSpace(config.TopicOrEntityId))
        {
            return BuildUnavailableSample(
                config,
                "HomeAssistant",
                "ha:unconfigured",
                "Home Assistant Sensor",
                SensorStatus.Disconnected,
                "Home Assistant base URL or entity_id is not configured.");
        }

        var baseUrl = NormalizeHttpBaseUrl(config.Endpoint, config.UseTls, config.Port);
        var entityId = config.TopicOrEntityId.Trim();
        var url = $"{baseUrl}/api/states/{Uri.EscapeDataString(entityId)}";
        var deviceId = $"ha:{entityId}";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            var token = _secretStore.LoadSecret(config.SecretKey);
            if (!string.IsNullOrWhiteSpace(token))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return BuildUnavailableSample(
                    config,
                    "HomeAssistant",
                    deviceId,
                    $"Home Assistant ({entityId})",
                    SensorStatus.Faulted,
                    $"Home Assistant authentication failed ({(int)resp.StatusCode} {resp.ReasonPhrase}).");
            }

            if (!resp.IsSuccessStatusCode)
            {
                return BuildUnavailableSample(
                    config,
                    "HomeAssistant",
                    deviceId,
                    $"Home Assistant ({entityId})",
                    SensorStatus.Disconnected,
                    $"Home Assistant HTTP {(int)resp.StatusCode}: {resp.ReasonPhrase}");
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseHomeAssistantState(config, deviceId, entityId, json);
        }
        catch (Exception ex)
        {
            return BuildUnavailableSample(
                config,
                "HomeAssistant",
                deviceId,
                $"Home Assistant ({entityId})",
                SensorStatus.Disconnected,
                $"Home Assistant request failed: {ex.Message}");
        }
    }

    internal static TelemetrySample ParseHomeAssistantState(
        SmartMeterConfig config,
        string deviceId,
        string entityId,
        string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var stateStr = SmartMeterPayloadParser.TryGetPropertyIgnoreCase(root, "state", out var stateEl)
            ? stateEl.GetString()
            : null;

        if (string.IsNullOrWhiteSpace(stateStr)
            || string.Equals(stateStr, "unavailable", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stateStr, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            return BuildUnavailableSample(
                config,
                "HomeAssistant",
                deviceId,
                $"Home Assistant ({entityId})",
                SensorStatus.Disconnected,
                $"Home Assistant entity '{entityId}' reported state '{stateStr ?? "null"}'.");
        }

        if (!double.TryParse(stateStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var stateVal))
        {
            return BuildUnavailableSample(
                config,
                "HomeAssistant",
                deviceId,
                $"Home Assistant ({entityId})",
                SensorStatus.Faulted,
                $"Home Assistant entity '{entityId}' state '{stateStr}' is not numeric.");
        }

        string? unit = null;
        double? va = null, pf = null, v = null, a = null, wh = null;
        var friendlyName = $"Home Assistant ({entityId})";

        if (SmartMeterPayloadParser.TryGetPropertyIgnoreCase(root, "attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
        {
            if (SmartMeterPayloadParser.TryGetPropertyIgnoreCase(attrs, "unit_of_measurement", out var uEl))
            {
                unit = uEl.GetString();
            }

            if (SmartMeterPayloadParser.TryGetPropertyIgnoreCase(attrs, "friendly_name", out var fnEl) && !string.IsNullOrWhiteSpace(fnEl.GetString()))
            {
                friendlyName = fnEl.GetString()!;
            }

            va = SmartMeterPayloadParser.ReadDouble(attrs, "apparent_power", "va");
            pf = SmartMeterPayloadParser.ReadDouble(attrs, "power_factor", "pf");
            v = SmartMeterPayloadParser.ReadDouble(attrs, "voltage");
            a = SmartMeterPayloadParser.ReadDouble(attrs, "current");
            wh = SmartMeterPayloadParser.ReadDouble(attrs, "energy_wh")
                ?? (SmartMeterPayloadParser.ReadDouble(attrs, "energy_kwh", "total_kwh") is double kwhAttr ? kwhAttr * 1000.0 : null);
        }

        double? watts = null;
        if (string.Equals(unit, "kW", StringComparison.OrdinalIgnoreCase))
        {
            watts = stateVal * 1000.0;
        }
        else if (string.Equals(unit, "VA", StringComparison.OrdinalIgnoreCase))
        {
            va = stateVal;
        }
        else
        {
            watts = stateVal;
        }

        return BuildSampleFromQuantities(
            config,
            "HomeAssistant",
            deviceId,
            friendlyName,
            watts,
            va,
            pf,
            v,
            a,
            wh,
            DateTimeOffset.UtcNow);
    }

    internal static string NormalizeHttpBaseUrl(string endpoint, bool useTls, int port)
    {
        var raw = endpoint.Trim().TrimEnd('/');
        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var scheme = useTls ? "https" : "http";
            var hasPort = raw.Contains(':', StringComparison.Ordinal);
            raw = hasPort || port <= 0
                ? $"{scheme}://{raw}"
                : $"{scheme}://{raw}:{port}";
        }

        return raw.TrimEnd('/');
    }
}

public sealed class ShellySmartMeterClient : SmartMeterClientBase
{
    private readonly ISmartMeterSecretStore _secretStore;
    private readonly HttpClient _http;

    public override SmartMeterProviderType ProviderType => SmartMeterProviderType.ShellyGen2;

    public ShellySmartMeterClient(ISmartMeterSecretStore secretStore, HttpClient? httpClient = null)
    {
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    }

    public override async Task<TelemetrySample> PollAsync(SmartMeterConfig config, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(config.Endpoint))
        {
            return BuildUnavailableSample(
                config,
                "Shelly",
                "shelly:unconfigured",
                "Shelly Smart Meter",
                SensorStatus.Disconnected,
                "Shelly endpoint is not configured.");
        }

        var baseUrl = HomeAssistantSmartMeterClient.NormalizeHttpBaseUrl(config.Endpoint, config.UseTls, config.Port > 0 ? config.Port : 80);
        var channel = string.IsNullOrWhiteSpace(config.TopicOrEntityId) ? "0" : config.TopicOrEntityId.Trim();
        var deviceId = $"shelly:{baseUrl}:{channel}";
        var secret = _secretStore.LoadSecret(config.SecretKey);

        // Try Shelly Gen2/Gen3 RPC endpoints first (Switch, PM1, EM1, EM)
        var rpcCandidates = new[]
        {
            $"{baseUrl}/rpc/Switch.GetStatus?id={Uri.EscapeDataString(channel)}",
            $"{baseUrl}/rpc/PM1.GetStatus?id={Uri.EscapeDataString(channel)}",
            $"{baseUrl}/rpc/EM1.GetStatus?id={Uri.EscapeDataString(channel)}",
            $"{baseUrl}/rpc/EM.GetStatus?id={Uri.EscapeDataString(channel)}"
        };

        try
        {
            foreach (var rpcUrl in rpcCandidates)
            {
                using var req = CreateAuthorizedRequest(rpcUrl, config.Username, secret);
                using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    var parsed = ParseShellyGen2(body);
                    if (parsed.Watts is not null || parsed.ApparentVa is not null)
                    {
                        return BuildSampleFromQuantities(
                            config,
                            "Shelly",
                            deviceId,
                            $"Shelly Gen2/3 ({channel})",
                            parsed.Watts,
                            parsed.ApparentVa,
                            parsed.PowerFactor,
                            parsed.Voltage,
                            parsed.Current,
                            parsed.EnergyWh,
                            DateTimeOffset.UtcNow);
                    }
                }
                else if (resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    return BuildUnavailableSample(
                        config,
                        "Shelly",
                        deviceId,
                        $"Shelly ({channel})",
                        SensorStatus.Faulted,
                        "Shelly HTTP authentication failed (401 Unauthorized).");
                }
            }

            // Fallback to Shelly Gen1 /status
            using var gen1Req = CreateAuthorizedRequest($"{baseUrl}/status", config.Username, secret);
            using var gen1Resp = await _http.SendAsync(gen1Req, cancellationToken).ConfigureAwait(false);
            if (!gen1Resp.IsSuccessStatusCode)
            {
                return BuildUnavailableSample(
                    config,
                    "Shelly",
                    deviceId,
                    $"Shelly ({channel})",
                    SensorStatus.Disconnected,
                    $"Shelly HTTP {(int)gen1Resp.StatusCode}: {gen1Resp.ReasonPhrase}");
            }

            var gen1Body = await gen1Resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var gen1Parsed = ParseShellyGen1(gen1Body, int.TryParse(channel, out var chIdx) ? chIdx : 0);
            return BuildSampleFromQuantities(
                config,
                "Shelly",
                deviceId,
                $"Shelly Gen1 ({channel})",
                gen1Parsed.Watts,
                gen1Parsed.ApparentVa,
                gen1Parsed.PowerFactor,
                gen1Parsed.Voltage,
                gen1Parsed.Current,
                gen1Parsed.EnergyWh,
                DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            return BuildUnavailableSample(
                config,
                "Shelly",
                deviceId,
                $"Shelly ({channel})",
                SensorStatus.Disconnected,
                $"Shelly polling failed: {ex.Message}");
        }
    }

    internal static SmartMeterPayloadParser.ParsedQuantities ParseShellyGen2(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var w = SmartMeterPayloadParser.ReadDouble(root, "apower", "act_power", "total_act_power", "power");
        var va = SmartMeterPayloadParser.ReadDouble(root, "aprt_power", "total_aprt_power", "apparent_power");
        var pf = SmartMeterPayloadParser.ReadDouble(root, "pf", "a_pf");
        var v = SmartMeterPayloadParser.ReadDouble(root, "voltage", "a_voltage");
        var a = SmartMeterPayloadParser.ReadDouble(root, "current", "a_current", "total_current");

        double? energyWh = null;
        if (SmartMeterPayloadParser.TryGetPropertyIgnoreCase(root, "aenergy", out var aenergy) && aenergy.ValueKind == JsonValueKind.Object)
        {
            energyWh = SmartMeterPayloadParser.ReadDouble(aenergy, "total");
        }
        energyWh ??= SmartMeterPayloadParser.ReadDouble(root, "total_act_energy", "total_act");

        return new SmartMeterPayloadParser.ParsedQuantities(w, va, pf, v, a, energyWh);
    }

    internal static SmartMeterPayloadParser.ParsedQuantities ParseShellyGen1(string json, int channelIndex)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (SmartMeterPayloadParser.TryGetPropertyIgnoreCase(root, "meters", out var meters)
            && meters.ValueKind == JsonValueKind.Array
            && meters.GetArrayLength() > 0)
        {
            var idx = Math.Clamp(channelIndex, 0, meters.GetArrayLength() - 1);
            var m = meters[idx];
            var w = SmartMeterPayloadParser.ReadDouble(m, "power");
            var totalWattMinutes = SmartMeterPayloadParser.ReadDouble(m, "total");
            return new SmartMeterPayloadParser.ParsedQuantities(
                w,
                null,
                null,
                null,
                null,
                totalWattMinutes is double wm ? wm / 60.0 : null);
        }

        if (SmartMeterPayloadParser.TryGetPropertyIgnoreCase(root, "emeters", out var emeters)
            && emeters.ValueKind == JsonValueKind.Array
            && emeters.GetArrayLength() > 0)
        {
            var idx = Math.Clamp(channelIndex, 0, emeters.GetArrayLength() - 1);
            var em = emeters[idx];
            var w = SmartMeterPayloadParser.ReadDouble(em, "power");
            var pf = SmartMeterPayloadParser.ReadDouble(em, "pf");
            var v = SmartMeterPayloadParser.ReadDouble(em, "voltage");
            var totalWh = SmartMeterPayloadParser.ReadDouble(em, "total");
            return new SmartMeterPayloadParser.ParsedQuantities(w, null, pf, v, null, totalWh);
        }

        return new SmartMeterPayloadParser.ParsedQuantities(null, null, null, null, null, null);
    }

    private static HttpRequestMessage CreateAuthorizedRequest(string url, string username, string? secret)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(secret))
        {
            var user = string.IsNullOrWhiteSpace(username) ? "admin" : username;
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{secret}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
        }
        return req;
    }
}

public sealed class EspHomeSmartMeterClient : SmartMeterClientBase
{
    private readonly ISmartMeterSecretStore _secretStore;
    private readonly HttpClient _http;

    public override SmartMeterProviderType ProviderType => SmartMeterProviderType.EspHome;

    public EspHomeSmartMeterClient(ISmartMeterSecretStore secretStore, HttpClient? httpClient = null)
    {
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    }

    public override async Task<TelemetrySample> PollAsync(SmartMeterConfig config, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(config.Endpoint) || string.IsNullOrWhiteSpace(config.TopicOrEntityId))
        {
            return BuildUnavailableSample(
                config,
                "ESPHome",
                "esphome:unconfigured",
                "ESPHome Power Sensor",
                SensorStatus.Disconnected,
                "ESPHome device endpoint or sensor ID is not configured.");
        }

        var baseUrl = HomeAssistantSmartMeterClient.NormalizeHttpBaseUrl(config.Endpoint, config.UseTls, config.Port > 0 ? config.Port : 80);
        var sensorSlug = config.TopicOrEntityId.Trim().TrimStart('/');
        var path = sensorSlug.StartsWith("sensor/", StringComparison.OrdinalIgnoreCase)
            ? sensorSlug
            : $"sensor/{sensorSlug}";
        var url = $"{baseUrl}/{path}";
        var deviceId = $"esphome:{baseUrl}:{sensorSlug}";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            var secret = _secretStore.LoadSecret(config.SecretKey);
            if (!string.IsNullOrWhiteSpace(secret))
            {
                var user = string.IsNullOrWhiteSpace(config.Username) ? "esphome" : config.Username;
                req.Headers.Authorization = new AuthenticationHeaderValue(
                    "Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{secret}")));
            }

            using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return BuildUnavailableSample(
                    config,
                    "ESPHome",
                    deviceId,
                    $"ESPHome ({sensorSlug})",
                    SensorStatus.Disconnected,
                    $"ESPHome HTTP {(int)resp.StatusCode}: {resp.ReasonPhrase}");
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseEspHomeSensor(config, deviceId, sensorSlug, json);
        }
        catch (Exception ex)
        {
            return BuildUnavailableSample(
                config,
                "ESPHome",
                deviceId,
                $"ESPHome ({sensorSlug})",
                SensorStatus.Disconnected,
                $"ESPHome request failed: {ex.Message}");
        }
    }

    internal static TelemetrySample ParseEspHomeSensor(
        SmartMeterConfig config,
        string deviceId,
        string sensorSlug,
        string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var value = SmartMeterPayloadParser.ReadDouble(root, "value");
        var stateStr = SmartMeterPayloadParser.TryGetPropertyIgnoreCase(root, "state", out var stateEl)
            ? stateEl.GetString()
            : null;
        var name = SmartMeterPayloadParser.TryGetPropertyIgnoreCase(root, "name", out var nameEl) && !string.IsNullOrWhiteSpace(nameEl.GetString())
            ? nameEl.GetString()!
            : $"ESPHome ({sensorSlug})";

        if (value is null && !string.IsNullOrWhiteSpace(stateStr))
        {
            var token = stateStr.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                value = parsed;
            }
        }

        if (value is null)
        {
            return BuildUnavailableSample(
                config,
                "ESPHome",
                deviceId,
                name,
                SensorStatus.Faulted,
                $"ESPHome sensor '{sensorSlug}' returned no numeric value.");
        }

        var isKw = stateStr is not null && stateStr.Contains("kW", StringComparison.OrdinalIgnoreCase);
        var isVa = stateStr is not null && stateStr.Contains("VA", StringComparison.OrdinalIgnoreCase);

        return BuildSampleFromQuantities(
            config,
            "ESPHome",
            deviceId,
            name,
            isVa ? null : (isKw ? value.Value * 1000.0 : value.Value),
            isVa ? value.Value : null,
            null,
            null,
            null,
            null,
            DateTimeOffset.UtcNow);
    }
}
