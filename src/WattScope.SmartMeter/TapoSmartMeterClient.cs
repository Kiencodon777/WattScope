using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WattScope.Core.Enums;
using WattScope.Core.Models;

namespace WattScope.SmartMeter;

public sealed class TapoSmartMeterClient : SmartMeterClientBase
{
    private readonly ISmartMeterSecretStore _secretStore;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);

    private KlapSession? _session;
    private string? _sessionSignature;

    public override SmartMeterProviderType ProviderType => SmartMeterProviderType.Tapo;

    public TapoSmartMeterClient(ISmartMeterSecretStore secretStore, HttpClient? httpClient = null)
    {
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _http = httpClient ?? new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
    }

    public override async Task<TelemetrySample> PollAsync(SmartMeterConfig config, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(config.Endpoint))
        {
            return BuildUnavailableSample(
                config,
                "Tapo",
                "tapo:unconfigured",
                "TP-Link Tapo Smart Plug",
                SensorStatus.Disconnected,
                "Tapo IP/endpoint is not configured.");
        }

        var baseUrl = HomeAssistantSmartMeterClient.NormalizeHttpBaseUrl(
            config.Endpoint,
            useTls: false,
            config.Port > 0 && config.Port != 1883 ? config.Port : 80);
        var deviceId = $"tapo:{baseUrl}";
        var password = _secretStore.LoadSecret(config.SecretKey);

        if (string.IsNullOrWhiteSpace(config.Username) || string.IsNullOrEmpty(password))
        {
            return BuildUnavailableSample(
                config,
                "Tapo",
                deviceId,
                "TP-Link Tapo Smart Plug",
                SensorStatus.Faulted,
                "Tapo TP-Link account email or password is missing in credential store.");
        }

        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var sig = $"{baseUrl}|{config.Username}|{config.SecretKey}";
            if (_session is null || !string.Equals(_sessionSignature, sig, StringComparison.Ordinal))
            {
                var handshake = await EstablishKlapV2SessionAsync(baseUrl, config.Username, password, cancellationToken)
                    .ConfigureAwait(false);
                if (!handshake.Success)
                {
                    _session = null;
                    _sessionSignature = null;
                    return BuildUnavailableSample(
                        config,
                        "Tapo",
                        deviceId,
                        "TP-Link Tapo Smart Plug",
                        handshake.Status,
                        handshake.ErrorMessage!);
                }

                _session = handshake.Session;
                _sessionSignature = sig;
            }

            var responseJson = await SendKlapRequestAsync(_session!, baseUrl, "{\"method\":\"get_energy_usage\"}", cancellationToken)
                .ConfigureAwait(false);
            if (!responseJson.Success)
            {
                // Retry handshake once if session expired
                if (responseJson.ShouldReauthenticate)
                {
                    var reAuth = await EstablishKlapV2SessionAsync(baseUrl, config.Username, password, cancellationToken)
                        .ConfigureAwait(false);
                    if (reAuth.Success)
                    {
                        _session = reAuth.Session;
                        responseJson = await SendKlapRequestAsync(_session!, baseUrl, "{\"method\":\"get_energy_usage\"}", cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        _session = null;
                        _sessionSignature = null;
                        return BuildUnavailableSample(
                            config,
                            "Tapo",
                            deviceId,
                            "TP-Link Tapo Smart Plug",
                            reAuth.Status,
                            reAuth.ErrorMessage!);
                    }
                }

                if (!responseJson.Success)
                {
                    _session = null;
                    return BuildUnavailableSample(
                        config,
                        "Tapo",
                        deviceId,
                        "TP-Link Tapo Smart Plug",
                        responseJson.Status,
                        responseJson.ErrorMessage!);
                }
            }

            return ParseTapoEnergyUsage(config, deviceId, responseJson.Payload!);
        }
        catch (Exception ex)
        {
            _session = null;
            return BuildUnavailableSample(
                config,
                "Tapo",
                deviceId,
                "TP-Link Tapo Smart Plug",
                SensorStatus.Disconnected,
                $"Tapo communication error: {ex.Message}");
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    internal static TelemetrySample ParseTapoEnergyUsage(SmartMeterConfig config, string deviceId, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (SmartMeterPayloadParser.TryGetPropertyIgnoreCase(root, "error_code", out var errEl)
            && errEl.ValueKind == JsonValueKind.Number
            && errEl.GetInt32() != 0)
        {
            return BuildUnavailableSample(
                config,
                "Tapo",
                deviceId,
                "TP-Link Tapo Smart Plug",
                SensorStatus.Faulted,
                $"Tapo device returned error_code={errEl.GetInt32()}.");
        }

        if (!SmartMeterPayloadParser.TryGetPropertyIgnoreCase(root, "result", out var result)
            || result.ValueKind != JsonValueKind.Object)
        {
            return BuildUnavailableSample(
                config,
                "Tapo",
                deviceId,
                "TP-Link Tapo Smart Plug",
                SensorStatus.Faulted,
                "Tapo get_energy_usage response missing 'result' object.");
        }

        // Tapo P110/P115 reports current_power in milliwatts (mW)
        var currentPowerMw = SmartMeterPayloadParser.ReadDouble(result, "current_power");
        var watts = currentPowerMw is double mw ? mw / 1000.0 : SmartMeterPayloadParser.ReadDouble(result, "power", "power_w");
        var todayWh = SmartMeterPayloadParser.ReadDouble(result, "today_energy");
        var monthWh = SmartMeterPayloadParser.ReadDouble(result, "month_energy");

        return BuildSampleFromQuantities(
            config,
            "Tapo",
            deviceId,
            "TP-Link Tapo Smart Plug",
            watts,
            null,
            null,
            null,
            null,
            monthWh ?? todayWh,
            DateTimeOffset.UtcNow);
    }

    private async Task<(bool Success, KlapSession? Session, SensorStatus Status, string? ErrorMessage)> EstablishKlapV2SessionAsync(
        string baseUrl,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        try
        {
            var localAuthHash = ComputeKlapV2AuthHash(username, password);
            var localSeed = RandomNumberGenerator.GetBytes(16);

            using var req1 = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/app/handshake1")
            {
                Content = new ByteArrayContent(localSeed)
            };
            req1.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

            using var resp1 = await _http.SendAsync(req1, cancellationToken).ConfigureAwait(false);
            if (resp1.StatusCode == HttpStatusCode.NotFound)
            {
                return (false, null, SensorStatus.Unsupported, "Tapo endpoint returned 404 on /app/handshake1 (device may require newer firmware or unsupported legacy passthrough).");
            }
            if (!resp1.IsSuccessStatusCode)
            {
                return (false, null, SensorStatus.Disconnected, $"Tapo handshake1 failed with HTTP {(int)resp1.StatusCode} {resp1.ReasonPhrase}.");
            }

            var body1 = await resp1.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (body1.Length < 48)
            {
                return (false, null, SensorStatus.Faulted, $"Tapo handshake1 returned unexpected {body1.Length}-byte challenge payload.");
            }

            var remoteSeed = body1[..16];
            if (!VerifyServerChallenge(body1, localSeed, remoteSeed, localAuthHash))
            {
                return (false, null, SensorStatus.Faulted, "Tapo KLAP v2 authentication challenge failed (credential mismatch or unsupported KLAP variant).");
            }

            var cookieHeader = ExtractSessionCookie(resp1);
            var clientProof = SHA256.HashData(Concat(remoteSeed, localSeed, localAuthHash));

            using var req2 = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/app/handshake2")
            {
                Content = new ByteArrayContent(clientProof)
            };
            req2.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req2.Headers.Add("Cookie", cookieHeader);
            }

            using var resp2 = await _http.SendAsync(req2, cancellationToken).ConfigureAwait(false);
            if (!resp2.IsSuccessStatusCode)
            {
                return (false, null, SensorStatus.Faulted, $"Tapo handshake2 rejected with HTTP {(int)resp2.StatusCode} {resp2.ReasonPhrase}.");
            }

            var seedCombo = Concat(localSeed, remoteSeed, localAuthHash);
            var key = SHA256.HashData(Concat("lsk"u8.ToArray(), seedCombo)).AsSpan(0, 16).ToArray();
            var ivSeqHash = SHA256.HashData(Concat("iv"u8.ToArray(), seedCombo));
            var ivPrefix = ivSeqHash.AsSpan(0, 12).ToArray();
            var seq = BinaryPrimitives.ReadInt32BigEndian(ivSeqHash.AsSpan(12, 4));
            var sigKey = SHA256.HashData(Concat("ldk"u8.ToArray(), seedCombo)).AsSpan(0, 28).ToArray();

            return (true, new KlapSession(key, ivPrefix, sigKey, seq, cookieHeader), SensorStatus.Ok, null);
        }
        catch (HttpRequestException ex)
        {
            return (false, null, SensorStatus.Disconnected, $"Tapo handshake network error: {ex.Message}");
        }
    }

    private async Task<(bool Success, string? Payload, SensorStatus Status, string? ErrorMessage, bool ShouldReauthenticate)> SendKlapRequestAsync(
        KlapSession session,
        string baseUrl,
        string jsonBody,
        CancellationToken cancellationToken)
    {
        var seq = session.NextSequence();
        var iv = BuildIv(session.IvPrefix, seq);
        var plainBytes = Encoding.UTF8.GetBytes(jsonBody);
        var cipherBytes = EncryptAes128Cbc(session.Key, iv, plainBytes);

        var seqBytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(seqBytes, seq);
        var signature = SHA256.HashData(Concat(session.SigKey, seqBytes, cipherBytes));
        var payload = Concat(signature, cipherBytes);

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/app/request?seq={seq}")
        {
            Content = new ByteArrayContent(payload)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (!string.IsNullOrEmpty(session.CookieHeader))
        {
            req.Headers.Add("Cookie", session.CookieHeader);
        }

        using var resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Forbidden)
        {
            return (false, null, SensorStatus.Faulted, "Tapo session expired or rejected (403 Forbidden).", true);
        }

        if (!resp.IsSuccessStatusCode)
        {
            return (false, null, SensorStatus.Disconnected, $"Tapo request failed with HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}.", false);
        }

        var respBytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (respBytes.Length <= 32)
        {
            return (false, null, SensorStatus.Faulted, "Tapo encrypted response payload was truncated.", false);
        }

        var respCipher = respBytes.AsSpan(32).ToArray();
        var plainResp = DecryptAes128Cbc(session.Key, iv, respCipher);
        return (true, Encoding.UTF8.GetString(plainResp), SensorStatus.Ok, null, false);
    }

    private static bool VerifyServerChallenge(byte[] body1, byte[] localSeed, byte[] remoteSeed, byte[] localAuthHash)
    {
        var serverHash = body1.AsSpan(16, 32);
        var expectedServerHash = SHA256.HashData(Concat(localSeed, remoteSeed, localAuthHash));
        return CryptographicOperations.FixedTimeEquals(serverHash, expectedServerHash);
    }

    internal static byte[] ComputeKlapV2AuthHash(string username, string password)
    {
        var userHash = SHA1.HashData(Encoding.UTF8.GetBytes(username));
        var passHash = SHA1.HashData(Encoding.UTF8.GetBytes(password));
        return SHA256.HashData(Concat(userHash, passHash));
    }

    private static string? ExtractSessionCookie(HttpResponseMessage resp)
    {
        if (!resp.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            return null;
        }

        foreach (var c in cookies)
        {
            var semi = c.IndexOf(';');
            var kv = semi >= 0 ? c[..semi] : c;
            if (kv.StartsWith("TP_SESSIONID=", StringComparison.OrdinalIgnoreCase))
            {
                return kv;
            }
        }

        return null;
    }

    private static byte[] BuildIv(byte[] prefix12, int seq)
    {
        var iv = new byte[16];
        Buffer.BlockCopy(prefix12, 0, iv, 0, 12);
        BinaryPrimitives.WriteInt32BigEndian(iv.AsSpan(12, 4), seq);
        return iv;
    }

    private static byte[] EncryptAes128Cbc(byte[] key, byte[] iv, byte[] plain)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key;
        aes.IV = iv;
        using var enc = aes.CreateEncryptor();
        return enc.TransformFinalBlock(plain, 0, plain.Length);
    }

    private static byte[] DecryptAes128Cbc(byte[] key, byte[] iv, byte[] cipher)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key;
        aes.IV = iv;
        using var dec = aes.CreateDecryptor();
        return dec.TransformFinalBlock(cipher, 0, cipher.Length);
    }

    private static byte[] Concat(params byte[][] arrays)
    {
        var total = 0;
        foreach (var a in arrays) total += a.Length;
        var result = new byte[total];
        var offset = 0;
        foreach (var a in arrays)
        {
            Buffer.BlockCopy(a, 0, result, offset, a.Length);
            offset += a.Length;
        }
        return result;
    }

    private sealed class KlapSession
    {
        public byte[] Key { get; }
        public byte[] IvPrefix { get; }
        public byte[] SigKey { get; }
        public string? CookieHeader { get; }
        private int _seq;

        public KlapSession(byte[] key, byte[] ivPrefix, byte[] sigKey, int initialSeq, string? cookieHeader)
        {
            Key = key;
            IvPrefix = ivPrefix;
            SigKey = sigKey;
            _seq = initialSeq;
            CookieHeader = cookieHeader;
        }

        public int NextSequence() => Interlocked.Increment(ref _seq);
    }
}
