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

    private readonly string _pipeName;
    private readonly int _connectTimeoutMs;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public double LastRoundtripMs { get; private set; }

    public IpcPipeClient(
        string pipeName = PipeConstants.TelemetryPipeName,
        int connectTimeoutMs = PipeConstants.ConnectTimeoutMs)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? PipeConstants.TelemetryPipeName : pipeName;
        _connectTimeoutMs = connectTimeoutMs > 0 ? connectTimeoutMs : PipeConstants.ConnectTimeoutMs;
    }

    public async Task<IpcResponse> SendAsync(IpcRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var normalizedReq = string.IsNullOrWhiteSpace(request.CorrelationId)
            ? request with { CorrelationId = Guid.NewGuid().ToString("N") }
            : request;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();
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

            byte[] lenBuf = new byte[4];
            if (!await ReadExactAsync(client, lenBuf, cancellationToken).ConfigureAwait(false))
            {
                return new IpcResponse(false, "IPC pipe closed before response header.", null, normalizedReq.CorrelationId);
            }

            int respLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
            if (respLen <= 0 || respLen > MaxMessageBytes)
            {
                return new IpcResponse(false, $"Invalid IPC response length: {respLen}", null, normalizedReq.CorrelationId);
            }

            byte[] respBuf = new byte[respLen];
            if (!await ReadExactAsync(client, respBuf, cancellationToken).ConfigureAwait(false))
            {
                return new IpcResponse(false, "IPC pipe closed before response payload.", null, normalizedReq.CorrelationId);
            }

            sw.Stop();
            LastRoundtripMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);

            var resp = JsonSerializer.Deserialize<IpcResponse>(respBuf, JsonOptions);
            return resp ?? new IpcResponse(false, "Empty IPC response.", null, normalizedReq.CorrelationId);
        }
        finally
        {
            _gate.Release();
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
        var payload = JsonSerializer.Serialize(new AppEnergyQueryPayload(fromUtc, toUtc, 30), JsonOptions);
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

        var normalizedReq = new IpcRequest(
            IpcCommands.ShutdownService,
            null,
            Guid.NewGuid().ToString("N"));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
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
        finally
        {
            _gate.Release();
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

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed record AppEnergyQueryPayload(DateTimeOffset FromUtc, DateTimeOffset ToUtc, int Limit = 30);
}
