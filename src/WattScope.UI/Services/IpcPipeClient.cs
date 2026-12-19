using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.UI.Services;

public sealed class IpcPipeClient : IWattScopeIpcClient
{
    private const int MaxMessageBytes = 8 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private static readonly HashSet<string> FastCommands = new(StringComparer.Ordinal)
    {
        IpcCommands.GetLiveSnapshot,
        IpcCommands.GetServiceStatus,
        IpcCommands.GetCapabilityMatrix
    };

    private readonly string _pipeName;
    private readonly int _connectTimeoutMs;
    private readonly SemaphoreSlim _fastGate = new(1, 1);
    private NamedPipeClientStream? _fastPipe;
    private bool _disposed;

    public double LastRoundtripMs { get; private set; }

    public IpcPipeClient(
        string pipeName = PipeConstants.TelemetryPipeName,
        int connectTimeoutMs = PipeConstants.ConnectTimeoutMs)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? PipeConstants.TelemetryPipeName : pipeName;
        _connectTimeoutMs = connectTimeoutMs > 0 ? connectTimeoutMs : PipeConstants.ConnectTimeoutMs;
    }

    public Task<IpcResponse> SendAsync(IpcRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var normalizedReq = string.IsNullOrWhiteSpace(request.CorrelationId)
            ? request with { CorrelationId = Guid.NewGuid().ToString("N") }
            : request;

        return FastCommands.Contains(normalizedReq.Command)
            ? SendPooledFastAsync(normalizedReq, cancellationToken)
            : SendIsolatedAsync(normalizedReq, cancellationToken);
    }

    private async Task<IpcResponse> SendPooledFastAsync(IpcRequest req, CancellationToken ct)
    {
        await _fastGate.WaitAsync(ct).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                bool reusedExisting = _fastPipe is { IsConnected: true };
                try
                {
                    if (_fastPipe is not { IsConnected: true })
                    {
                        await ResetFastPipeAsync().ConfigureAwait(false);
                        var pipe = new NamedPipeClientStream(
                            serverName: ".",
                            pipeName: _pipeName,
                            direction: PipeDirection.InOut,
                            options: PipeOptions.Asynchronous,
                            impersonationLevel: TokenImpersonationLevel.Identification);
                        await pipe.ConnectAsync(_connectTimeoutMs, ct).ConfigureAwait(false);
                        _fastPipe = pipe;
                    }

                    var resp = await WriteAndReadFrameAsync(_fastPipe!, req, ct).ConfigureAwait(false);
                    if (resp is null)
                    {
                        await ResetFastPipeAsync().ConfigureAwait(false);
                        if (reusedExisting && attempt == 0)
                        {
                            continue;
                        }
                        return new IpcResponse(false, "IPC pipe closed before complete response.", null, req.CorrelationId);
                    }

                    sw.Stop();
                    LastRoundtripMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
                    return resp;
                }
                catch (OperationCanceledException)
                {
                    await ResetFastPipeAsync().ConfigureAwait(false);
                    throw;
                }
                catch (Exception ex) when (reusedExisting && attempt == 0 && ex is IOException or EndOfStreamException)
                {
                    await ResetFastPipeAsync().ConfigureAwait(false);
                }
                catch
                {
                    await ResetFastPipeAsync().ConfigureAwait(false);
                    throw;
                }
            }

            return new IpcResponse(false, "IPC connection failed.", null, req.CorrelationId);
        }
        finally
        {
            _fastGate.Release();
        }
    }

    private async Task<IpcResponse> SendIsolatedAsync(IpcRequest req, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        await using var client = new NamedPipeClientStream(
            serverName: ".",
            pipeName: _pipeName,
            direction: PipeDirection.InOut,
            options: PipeOptions.Asynchronous,
            impersonationLevel: TokenImpersonationLevel.Identification);

        await client.ConnectAsync(_connectTimeoutMs, ct).ConfigureAwait(false);
        var resp = await WriteAndReadFrameAsync(client, req, ct).ConfigureAwait(false);
        if (resp is null)
        {
            return new IpcResponse(false, "IPC pipe closed before response.", null, req.CorrelationId);
        }

        sw.Stop();
        LastRoundtripMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
        return resp;
    }

    private static async Task<IpcResponse?> WriteAndReadFrameAsync(NamedPipeClientStream pipe, IpcRequest req, CancellationToken ct)
    {
        byte[] reqBytes = JsonSerializer.SerializeToUtf8Bytes(req, JsonOptions);
        byte[] framed = new byte[4 + reqBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(framed.AsSpan(0, 4), reqBytes.Length);
        Buffer.BlockCopy(reqBytes, 0, framed, 4, reqBytes.Length);

        await pipe.WriteAsync(framed, ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);

        byte[] lenBuf = new byte[4];
        if (!await ReadExactAsync(pipe, lenBuf, ct).ConfigureAwait(false))
        {
            return null;
        }

        int respLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (respLen <= 0 || respLen > MaxMessageBytes)
        {
            throw new InvalidDataException($"Invalid IPC response length: {respLen}");
        }

        byte[] respBuf = new byte[respLen];
        if (!await ReadExactAsync(pipe, respBuf, ct).ConfigureAwait(false))
        {
            return null;
        }

        return JsonSerializer.Deserialize<IpcResponse>(respBuf, JsonOptions)
            ?? new IpcResponse(false, "Empty IPC response.", null, req.CorrelationId);
    }

    private async Task ResetFastPipeAsync()
    {
        var pipe = _fastPipe;
        _fastPipe = null;
        if (pipe is not null)
        {
            try
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    public async Task<LiveSnapshotDto?> GetLiveSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new IpcRequest(IpcCommands.GetLiveSnapshot), cancellationToken).ConfigureAwait(false);
        return DeserializePayload<LiveSnapshotDto>(resp);
    }

    public async Task<IReadOnlyList<SensorCapabilityEntry>> GetCapabilityMatrixAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new IpcRequest(IpcCommands.GetCapabilityMatrix), cancellationToken).ConfigureAwait(false);
        return DeserializePayload<List<SensorCapabilityEntry>>(resp) ?? [];
    }

    public async Task<TimelineSeriesResult?> GetRecentTimelineAsync(TimelineQuery query, CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Serialize(query, JsonOptions);
        var resp = await SendAsync(new IpcRequest(IpcCommands.GetRecentTimeline, payload), cancellationToken).ConfigureAwait(false);
        return DeserializePayload<TimelineSeriesResult>(resp);
    }

    public async Task<IReadOnlyList<AppEnergySample>> GetAppEnergyAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Serialize(new AppEnergyQueryPayload(fromUtc, toUtc, 50), JsonOptions);
        var resp = await SendAsync(new IpcRequest(IpcCommands.GetAppEnergy, payload), cancellationToken).ConfigureAwait(false);
        return DeserializePayload<List<AppEnergySample>>(resp) ?? [];
    }

    public async Task<bool> ReloadConfigAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new IpcRequest(IpcCommands.ReloadConfig), cancellationToken).ConfigureAwait(false);
        return resp.Success;
    }

    public async Task<TariffUpdateOutcome?> TriggerTariffCheckAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new IpcRequest(IpcCommands.TriggerTariffCheck), cancellationToken).ConfigureAwait(false);
        return DeserializePayload<TariffUpdateOutcome>(resp);
    }

    public async Task<bool> SyncSmartMeterNowAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new IpcRequest(IpcCommands.SyncSmartMeterNow), cancellationToken).ConfigureAwait(false);
        return resp.Success;
    }

    public async Task<bool> SetSamplingProfileAsync(SamplingPolicy policy, CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Serialize(policy, JsonOptions);
        var resp = await SendAsync(new IpcRequest(IpcCommands.SetSamplingProfile, payload), cancellationToken).ConfigureAwait(false);
        return resp.Success;
    }

    public async Task<bool> SaveSmartMeterSecretAsync(string secretKey, string secretValue, CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Serialize(new SaveSmartMeterSecretRequest(secretKey, secretValue), JsonOptions);
        var resp = await SendAsync(new IpcRequest(IpcCommands.SaveSmartMeterSecret, payload), cancellationToken).ConfigureAwait(false);
        return resp.Success;
    }

    public async Task<bool> ExportBackupAsync(string destPath, CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Serialize(new ExportBackupRequest(destPath), JsonOptions);
        var resp = await SendAsync(new IpcRequest(IpcCommands.ExportBackup, payload), cancellationToken).ConfigureAwait(false);
        return resp.Success;
    }

    public async Task<ServiceStatusDto?> GetServiceStatusAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new IpcRequest(IpcCommands.GetServiceStatus), cancellationToken).ConfigureAwait(false);
        return DeserializePayload<ServiceStatusDto>(resp);
    }

    public async Task<DatabaseIntegrityReport?> TriggerIntegrityCheckAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new IpcRequest(IpcCommands.TriggerIntegrityCheck), cancellationToken).ConfigureAwait(false);
        return DeserializePayload<DatabaseIntegrityReport>(resp);
    }

    public async Task<BillingResult?> GetBillingSummaryAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new IpcRequest("GetBillingSummary"), cancellationToken).ConfigureAwait(false);
        return DeserializePayload<BillingResult>(resp);
    }

    public async Task<bool> PauseMonitoringAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new IpcRequest(IpcCommands.PauseMonitoring), cancellationToken).ConfigureAwait(false);
        return resp.Success;
    }

    public async Task<bool> ResumeMonitoringAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new IpcRequest(IpcCommands.ResumeMonitoring), cancellationToken).ConfigureAwait(false);
        return resp.Success;
    }

    public async Task<bool> ShutdownServiceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _fastGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ResetFastPipeAsync().ConfigureAwait(false);
        }
        finally
        {
            _fastGate.Release();
        }

        var normalizedReq = new IpcRequest(
            IpcCommands.ShutdownService,
            null,
            Guid.NewGuid().ToString("N"));

        var sw = Stopwatch.StartNew();
        bool wroteRequest = false;
        try
        {
            await using var client = new NamedPipeClientStream(
                serverName: ".",
                pipeName: _pipeName,
                direction: PipeDirection.InOut,
                options: PipeOptions.Asynchronous,
                impersonationLevel: TokenImpersonationLevel.Identification);

            await client.ConnectAsync(_connectTimeoutMs, cancellationToken).ConfigureAwait(false);

            byte[] reqBytes = JsonSerializer.SerializeToUtf8Bytes(normalizedReq, JsonOptions);
            byte[] framed = new byte[4 + reqBytes.Length];
            BinaryPrimitives.WriteInt32LittleEndian(framed.AsSpan(0, 4), reqBytes.Length);
            Buffer.BlockCopy(reqBytes, 0, framed, 4, reqBytes.Length);

            await client.WriteAsync(framed, cancellationToken).ConfigureAwait(false);
            await client.FlushAsync(cancellationToken).ConfigureAwait(false);
            wroteRequest = true;

            byte[] lenBuf = new byte[4];
            if (!await ReadExactAsync(client, lenBuf, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            int respLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
            if (respLen <= 0 || respLen > MaxMessageBytes)
            {
                return false;
            }

            byte[] respBuf = new byte[respLen];
            if (!await ReadExactAsync(client, respBuf, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            sw.Stop();
            LastRoundtripMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);

            var resp = JsonSerializer.Deserialize<IpcResponse>(respBuf, JsonOptions);
            return resp?.Success ?? false;
        }
        catch (Exception ex) when (wroteRequest && ex is IOException or EndOfStreamException)
        {
            return true;
        }
    }

    private static T? DeserializePayload<T>(IpcResponse resp)
    {
        if (!resp.Success || string.IsNullOrWhiteSpace(resp.PayloadJson))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(resp.PayloadJson, JsonOptions);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return false;
            }
            total += n;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await ResetFastPipeAsync().ConfigureAwait(false);
        _fastGate.Dispose();
    }

    private sealed record AppEnergyQueryPayload(DateTimeOffset FromUtc, DateTimeOffset ToUtc, int Limit = 50);
}
