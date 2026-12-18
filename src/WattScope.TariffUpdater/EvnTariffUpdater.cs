using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.TariffUpdater;

public sealed record TariffManifestEnvelope(
    TariffSchedule Schedule,
    string ExpectedSha256);

public sealed record TariffUpdaterOptions
{
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public int MaxRetriesPerSource { get; init; } = 2;
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan RefreshInterval { get; init; } = TimeSpan.FromHours(24);
    public IReadOnlyList<string> OfficialUrls { get; init; } = EvnReferenceSeeds.OfficialTariffUrls;
    public IReadOnlyList<string> AllowedDomains { get; init; } =
    [
        "evn.com.vn",
        "cskh.evnspc.vn",
        "moit.gov.vn",
        "chinhphu.vn",
        "baochinhphu.vn"
    ];
    public string? CacheFilePath { get; init; }
    public string? LocalManifestPath { get; init; }
}

/// <summary>
/// Multi-source official EVN/MOIT/ChinhPhu tariff updater with TLS verification,
/// 15s timeout, exponential backoff, checksummed local manifest support,
/// fail-closed schema/SHA-256 validation, and offline fallback.
/// </summary>
public sealed class EvnTariffUpdater : ITariffUpdater, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly TariffUpdaterOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    private TariffSchedule _activeSchedule;
    private DateTimeOffset? _lastSuccessfulCheckUtc;

    public EvnTariffUpdater(
        TariffUpdaterOptions? options = null,
        HttpClient? httpClient = null,
        TariffSchedule? initialActiveSchedule = null,
        Func<DateTimeOffset>? utcNowProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delayProvider = null)
    {
        _options = options ?? new TariffUpdaterOptions();
        _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
        _delayAsync = delayProvider ?? ((ts, ct) => Task.Delay(ts, ct));

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
                // TLS validation remains strictly enabled by default (never bypassed).
            };
            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = _options.RequestTimeout
            };
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("WattScope-TariffUpdater/1.0 (+https://localhost)");
            _ownsHttpClient = true;
        }

        _activeSchedule = LoadInitialSchedule(initialActiveSchedule);
    }

    public TariffSchedule ActiveSchedule => _activeSchedule;

    public async Task<TariffUpdateOutcome> CheckForUpdatesAsync(bool force, CancellationToken cancellationToken = default)
    {
        var nowUtc = _utcNow();

        // Optional checksummed local JSON manifest override (offline or enterprise verified distribution).
        if (!string.IsNullOrWhiteSpace(_options.LocalManifestPath) && File.Exists(_options.LocalManifestPath))
        {
            var manifestOutcome = await TryLoadLocalManifestAsync(_options.LocalManifestPath, nowUtc, cancellationToken).ConfigureAwait(false);
            if (manifestOutcome is not null)
            {
                return manifestOutcome;
            }
        }

        if (!force &&
            _lastSuccessfulCheckUtc.HasValue &&
            (nowUtc - _lastSuccessfulCheckUtc.Value) < _options.RefreshInterval &&
            _activeSchedule.VerifiedFromOfficialWeb)
        {
            return new TariffUpdateOutcome(
                TariffUpdateStatus.AlreadyUpToDate,
                _activeSchedule,
                _activeSchedule.SourceUrl,
                "Active official tariff checked within the last 24 hours.",
                nowUtc);
        }

        var sawUnverifiedPayload = false;
        var lastError = "No official tariff endpoint reachable.";
        var lastAttemptedUrl = _options.OfficialUrls.FirstOrDefault() ?? string.Empty;

        foreach (var url in _options.OfficialUrls)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsAllowedHttpsUrl(url, out var uri))
            {
                sawUnverifiedPayload = true;
                lastError = $"Rejected non-HTTPS or disallowed tariff URL: '{url}'.";
                continue;
            }

            lastAttemptedUrl = uri!.ToString();
            var (fetchedHtml, fetchError) = await FetchWithBackoffAsync(uri, cancellationToken).ConfigureAwait(false);

            if (fetchedHtml is null)
            {
                lastError = fetchError ?? $"Failed to fetch '{lastAttemptedUrl}'.";
                continue;
            }

            var parsed = TariffHtmlParser.TryParseOfficialHtml(fetchedHtml, lastAttemptedUrl, nowUtc);
            if (parsed is null)
            {
                sawUnverifiedPayload = true;
                lastError = $"Downloaded content from '{lastAttemptedUrl}' failed fail-closed tariff validation.";
                continue;
            }

            var validation = TariffScheduleValidator.Validate(parsed);
            if (!validation.IsValid)
            {
                sawUnverifiedPayload = true;
                lastError = $"Parsed tariff rejected: {validation.Reason}";
                continue;
            }

            _lastSuccessfulCheckUtc = nowUtc;
            var unchanged = string.Equals(parsed.ContentSha256, _activeSchedule.ContentSha256, StringComparison.OrdinalIgnoreCase) &&
                            _activeSchedule.VerifiedFromOfficialWeb;

            _activeSchedule = parsed;
            TryPersistCache(parsed);

            return new TariffUpdateOutcome(
                unchanged ? TariffUpdateStatus.AlreadyUpToDate : TariffUpdateStatus.Updated,
                _activeSchedule,
                lastAttemptedUrl,
                unchanged
                    ? $"Verified tariff {_activeSchedule.VersionId} is already up to date."
                    : $"Verified updated tariff {_activeSchedule.VersionId} from {uri.Host}.",
                nowUtc);
        }

        // Fail closed: keep last valid cached or embedded seed schedule without mutating historical bills.
        if (sawUnverifiedPayload)
        {
            return new TariffUpdateOutcome(
                TariffUpdateStatus.UnverifiedRejected,
                _activeSchedule,
                lastAttemptedUrl,
                $"{lastError} Retained active schedule '{_activeSchedule.VersionId}'.",
                nowUtc);
        }

        return new TariffUpdateOutcome(
            TariffUpdateStatus.OfflineCachedFallback,
            _activeSchedule,
            _activeSchedule.SourceUrl,
            $"Offline fallback active ({lastError}). Using '{_activeSchedule.VersionId}' (VerifiedFromOfficialWeb={_activeSchedule.VerifiedFromOfficialWeb}).",
            nowUtc);
    }

    private async Task<TariffUpdateOutcome?> TryLoadLocalManifestAsync(
        string manifestPath,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        try
        {
            var json = await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false);
            var envelope = JsonSerializer.Deserialize<TariffManifestEnvelope>(json, JsonOptions);
            if (envelope?.Schedule is null || string.IsNullOrWhiteSpace(envelope.ExpectedSha256))
            {
                return new TariffUpdateOutcome(
                    TariffUpdateStatus.UnverifiedRejected,
                    _activeSchedule,
                    manifestPath,
                    "Local tariff manifest missing schedule or ExpectedSha256; rejected.",
                    nowUtc);
            }

            var canonicalHash = TariffScheduleValidator.ComputeCanonicalSha256(
                envelope.Schedule.VersionId,
                envelope.Schedule.Tiers,
                envelope.Schedule.AverageReferenceRateVnd,
                envelope.Schedule.VatRate);

            var payloadHash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope.Schedule, JsonOptions))))
                .ToLowerInvariant();

            var checksumMatches =
                string.Equals(envelope.ExpectedSha256, canonicalHash, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(envelope.ExpectedSha256, envelope.Schedule.ContentSha256, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(envelope.ExpectedSha256, payloadHash, StringComparison.OrdinalIgnoreCase);

            if (!checksumMatches)
            {
                return new TariffUpdateOutcome(
                    TariffUpdateStatus.UnverifiedRejected,
                    _activeSchedule,
                    manifestPath,
                    "Local tariff manifest SHA-256 verification failed; rejected.",
                    nowUtc);
            }

            var normalized = envelope.Schedule with
            {
                SourceKind = TariffSourceKind.UserCustomManifest,
                ContentSha256 = canonicalHash,
                SourceUrl = manifestPath,
                FetchedUtc = nowUtc
            };

            var validation = TariffScheduleValidator.Validate(normalized);
            if (!validation.IsValid)
            {
                return new TariffUpdateOutcome(
                    TariffUpdateStatus.UnverifiedRejected,
                    _activeSchedule,
                    manifestPath,
                    $"Local tariff manifest rejected: {validation.Reason}",
                    nowUtc);
            }

            var unchanged = string.Equals(normalized.ContentSha256, _activeSchedule.ContentSha256, StringComparison.OrdinalIgnoreCase);
            _activeSchedule = normalized;
            TryPersistCache(normalized);

            return new TariffUpdateOutcome(
                unchanged ? TariffUpdateStatus.AlreadyUpToDate : TariffUpdateStatus.Updated,
                _activeSchedule,
                manifestPath,
                $"Loaded checksum-verified local tariff manifest '{_activeSchedule.VersionId}'.",
                nowUtc);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new TariffUpdateOutcome(
                TariffUpdateStatus.UnverifiedRejected,
                _activeSchedule,
                manifestPath,
                $"Failed to parse local tariff manifest: {ex.Message}",
                nowUtc);
        }
    }

    private async Task<(string? Html, string? Error)> FetchWithBackoffAsync(Uri uri, CancellationToken cancellationToken)
    {
        var maxAttempts = Math.Max(1, _options.MaxRetriesPerSource + 1);
        string? lastErr = null;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(_options.RequestTimeout);

                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    lastErr = $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) from {uri.Host}";
                }
                else
                {
                    var content = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    return (content, null);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastErr = ex.Message;
            }

            if (attempt < maxAttempts - 1 && _options.InitialBackoff > TimeSpan.Zero)
            {
                var delay = TimeSpan.FromMilliseconds(_options.InitialBackoff.TotalMilliseconds * Math.Pow(2, attempt));
                await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        return (null, lastErr);
    }

    private bool IsAllowedHttpsUrl(string rawUrl, out Uri? uri)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host;
        return _options.AllowedDomains.Any(domain =>
            string.Equals(host, domain, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
    }

    private TariffSchedule LoadInitialSchedule(TariffSchedule? explicitInitial)
    {
        if (explicitInitial is not null && TariffScheduleValidator.Validate(explicitInitial).IsValid)
        {
            return explicitInitial;
        }

        if (!string.IsNullOrWhiteSpace(_options.CacheFilePath) && File.Exists(_options.CacheFilePath))
        {
            try
            {
                var json = File.ReadAllText(_options.CacheFilePath);
                var cached = JsonSerializer.Deserialize<TariffSchedule>(json, JsonOptions);
                if (cached is not null && TariffScheduleValidator.Validate(cached).IsValid)
                {
                    return cached;
                }
            }
            catch
            {
                // Corrupt cache fails closed to embedded reference seed.
            }
        }

        return EvnReferenceSeeds.CreateDecision2892ReferenceSeed();
    }

    private void TryPersistCache(TariffSchedule schedule)
    {
        if (string.IsNullOrWhiteSpace(_options.CacheFilePath))
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(_options.CacheFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(schedule, JsonOptions);
            File.WriteAllText(_options.CacheFilePath, json, Encoding.UTF8);
        }
        catch
        {
            // Non-fatal cache write failure; active in-memory schedule remains intact.
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
