using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.BackgroundService;

public sealed record AppEnergyQueryRequest(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    int Limit = 20);

public sealed class NamedPipeIpcClient : IWattScopeIpcClient
{
    private readonly string _pipeName;
    private readonly int _connectTimeoutMs;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public NamedPipeIpcClient(
        string pipeName = PipeConstants.TelemetryPipeName,
        int connectTimeoutMs = PipeConstants.ConnectTimeoutMs)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? PipeConstants.TelemetryPipeName : pipeName;
        _connectTimeoutMs = connectTimeoutMs > 0 ? connectTimeoutMs : PipeConstants.ConnectTimeoutMs;
    }

    public Task<IpcResponse> SendAsync(IpcRequest request, CancellationToken cancellationToken = default) =>
        SendCoreAsync(request, treatPostWritePipeCloseAsSuccess: false, cancellationToken);

    private async Task<IpcResponse> SendCoreAsync(
        IpcRequest request,
        bool treatPostWritePipeCloseAsSuccess,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var normalizedReq = string.IsNullOrWhiteSpace(request.CorrelationId)
            ? request with { CorrelationId = Guid.NewGuid().ToString("N") }
            : request;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var client = new NamedPipeClientStream(
                serverName: ".",
                pipeName: _pipeName,
                direction: PipeDirection.InOut,
                options: PipeOptions.Asynchronous,
                impersonationLevel: TokenImpersonationLevel.Identification);

            await client.ConnectAsync(_connectTimeoutMs, cancellationToken).ConfigureAwait(false);

            byte[] reqBytes = JsonSerializer.SerializeToUtf8Bytes(normalizedReq, NamedPipeIpcServer.JsonOptions);
            byte[] framed = new byte[4 + reqBytes.Length];
            BinaryPrimitives.WriteInt32LittleEndian(framed.AsSpan(0, 4), reqBytes.Length);
            Buffer.BlockCopy(reqBytes, 0, framed, 4, reqBytes.Length);

            await client.WriteAsync(framed, cancellationToken).ConfigureAwait(false);
            await client.FlushAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                byte[] lenBuf = new byte[4];
                if (!await NamedPipeIpcServer.ReadExactAsync(client, lenBuf, cancellationToken).ConfigureAwait(false))
                {
                    return treatPostWritePipeCloseAsSuccess
                        ? new IpcResponse(true, null, "true", normalizedReq.CorrelationId)
                        : new IpcResponse(false, "IPC pipe closed before response header.", null, normalizedReq.CorrelationId);
                }

                int respLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                if (respLen <= 0 || respLen > NamedPipeIpcServer.MaxMessageBytes)
                {
                    return new IpcResponse(false, $"Invalid IPC response length: {respLen}", null, normalizedReq.CorrelationId);
                }

                byte[] respBuf = new byte[respLen];
                if (!await NamedPipeIpcServer.ReadExactAsync(client, respBuf, cancellationToken).ConfigureAwait(false))
                {
                    return treatPostWritePipeCloseAsSuccess
                        ? new IpcResponse(true, null, "true", normalizedReq.CorrelationId)
                        : new IpcResponse(false, "IPC pipe closed before response payload.", null, normalizedReq.CorrelationId);
                }

                var resp = JsonSerializer.Deserialize<IpcResponse>(respBuf, NamedPipeIpcServer.JsonOptions);
                return resp ?? new IpcResponse(false, "Empty IPC response.", null, normalizedReq.CorrelationId);
            }
            catch (Exception ex) when (treatPostWritePipeCloseAsSuccess && ex is IOException or EndOfStreamException)
            {
                return new IpcResponse(true, null, "true", normalizedReq.CorrelationId);
            }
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
        var payload = JsonSerializer.Serialize(query, NamedPipeIpcServer.JsonOptions);
        var resp = await SendAsync(new IpcRequest(IpcCommands.GetRecentTimeline, payload), cancellationToken).ConfigureAwait(false);
        return DeserializePayload<TimelineSeriesResult>(resp);
    }

    public async Task<IReadOnlyList<AppEnergySample>> GetAppEnergyAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Serialize(new AppEnergyQueryRequest(fromUtc, toUtc), NamedPipeIpcServer.JsonOptions);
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
        var payload = JsonSerializer.Serialize(policy, NamedPipeIpcServer.JsonOptions);
        var resp = await SendAsync(new IpcRequest(IpcCommands.SetSamplingProfile, payload), cancellationToken).ConfigureAwait(false);
        return resp.Success;
    }

    public async Task<bool> SaveSmartMeterSecretAsync(string secretKey, string secretValue, CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Serialize(new SaveSmartMeterSecretRequest(secretKey, secretValue), NamedPipeIpcServer.JsonOptions);
        var resp = await SendAsync(new IpcRequest(IpcCommands.SaveSmartMeterSecret, payload), cancellationToken).ConfigureAwait(false);
        return resp.Success;
    }

    public async Task<bool> ExportBackupAsync(string destPath, CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Serialize(new ExportBackupRequest(destPath), NamedPipeIpcServer.JsonOptions);
        var resp = await SendAsync(new IpcRequest(IpcCommands.ExportBackup, payload), cancellationToken).ConfigureAwait(false);
        return resp.Success;
    }

    public async Task<ServiceStatusDto?> GetServiceStatusAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new IpcRequest(IpcCommands.GetServiceStatus), cancellationToken).ConfigureAwait(false);
        return DeserializePayload<ServiceStatusDto>(resp);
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
        var resp = await SendCoreAsync(new IpcRequest(IpcCommands.ShutdownService), treatPostWritePipeCloseAsSuccess: true, cancellationToken).ConfigureAwait(false);
        return resp.Success;
    }

    public async Task<BillingResult?> GetBillingSummaryAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new IpcRequest("GetBillingSummary"), cancellationToken).ConfigureAwait(false);
        return DeserializePayload<BillingResult>(resp);
    }

    private static T? DeserializePayload<T>(IpcResponse resp)
    {
        if (!resp.Success || string.IsNullOrWhiteSpace(resp.PayloadJson))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(resp.PayloadJson, NamedPipeIpcServer.JsonOptions);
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
}
