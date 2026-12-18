using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Serilog;
using WattScope.Core.Constants;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.BackgroundService;

public sealed class NamedPipeIpcServer : IWattScopeIpcServer
{
    public const int MaxMessageBytes = 8 * 1024 * 1024; // 8 MiB hard cap

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly string _pipeName;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private bool _disposed;

    public NamedPipeIpcServer(string pipeName = PipeConstants.TelemetryPipeName)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? PipeConstants.TelemetryPipeName : pipeName;
    }

    public string PipeName => _pipeName;

    public static PipeSecurity CreateDefaultPipeSecurity()
    {
        var security = new PipeSecurity();

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));

        return security;
    }

    public Task StartAsync(Func<IpcRequest, CancellationToken, Task<IpcResponse>> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_listenTask is not null)
        {
            throw new InvalidOperationException("IPC server is already started.");
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _listenTask = Task.Run(() => ListenLoopAsync(handler, _cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_cts is null)
        {
            return;
        }

        try
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore cancellation race
        }

        if (_listenTask is not null)
        {
            try
            {
                await _listenTask.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Log.Warning("NamedPipeIpcServer listener did not exit within 3s on stop.");
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private async Task ListenLoopAsync(Func<IpcRequest, CancellationToken, Task<IpcResponse>> handler, CancellationToken ct)
    {
        var pipeSecurity = CreateDefaultPipeSecurity();

        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    _pipeName,
                    PipeDirection.InOut,
                    PipeConstants.MaxServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 65536,
                    outBufferSize: 65536,
                    pipeSecurity);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                await HandleClientSessionAsync(server, handler, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "NamedPipeIpcServer accept/session error on pipe {PipeName}", _pipeName);
                try
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                if (server is not null)
                {
                    try
                    {
                        if (server.IsConnected)
                        {
                            server.Disconnect();
                        }
                    }
                    catch
                    {
                    }
                    await server.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task HandleClientSessionAsync(
        NamedPipeServerStream server,
        Func<IpcRequest, CancellationToken, Task<IpcResponse>> handler,
        CancellationToken ct)
    {
        while (server.IsConnected && !ct.IsCancellationRequested)
        {
            var (request, newlineMode, eof, framingError) = await ReadRequestFrameAsync(server, ct).ConfigureAwait(false);
            if (framingError is not null)
            {
                await WriteResponseFrameAsync(server, new IpcResponse(false, framingError), newlineMode, ct).ConfigureAwait(false);
                // Give the client up to 100ms to read the bounded error frame or close before server.Disconnect()
                // so unread bytes in the pipe buffer are not discarded by an immediate disconnect.
                try
                {
                    using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    drainCts.CancelAfter(100);
                    _ = await server.ReadAsync(new byte[1], drainCts.Token).ConfigureAwait(false);
                }
                catch
                {
                }
                break;
            }
            if (eof)
            {
                break;
            }

            IpcResponse response;
            if (request is null)
            {
                response = new IpcResponse(false, "Malformed IPC request payload.");
            }
            else
            {
                try
                {
                    response = await handler(request, ct).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(response.CorrelationId) && !string.IsNullOrEmpty(request.CorrelationId))
                    {
                        response = response with { CorrelationId = request.CorrelationId };
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    response = new IpcResponse(false, ex.Message, null, request.CorrelationId);
                }
            }

            await WriteResponseFrameAsync(server, response, newlineMode, ct).ConfigureAwait(false);
        }
    }

    internal static async Task<(IpcRequest? Request, bool NewlineMode, bool Eof, string? FramingError)> ReadRequestFrameAsync(
        Stream stream,
        CancellationToken ct)
    {
        byte[] header = new byte[4];
        int firstRead = await ReadAtMostAsync(stream, header, 0, 4, ct).ConfigureAwait(false);
        if (firstRead == 0)
        {
            return (null, false, true, null);
        }

        if (firstRead < 4)
        {
            // Incomplete header unless it's tiny newline JSON (<4 bytes is never valid IpcRequest)
            return (null, false, true, null);
        }

        // Unambiguous framing detection:
        // Valid UTF-8 JSON never contains 0x00, whereas any 4-byte LE length < 16 MiB has header[3] == 0x00.
        bool isLengthPrefixed = header[3] == 0 || header[2] == 0 || header[1] == 0 || header[0] == 0;
        if (isLengthPrefixed)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length <= 0 || length > MaxMessageBytes)
            {
                return (null, false, true, $"IPC request length {length} exceeds allowed bounds (1..{MaxMessageBytes} bytes).");
            }

            byte[] payload = new byte[length];
            bool ok = await ReadExactAsync(stream, payload, ct).ConfigureAwait(false);
            if (!ok)
            {
                return (null, false, true, null);
            }

            try
            {
                var req = JsonSerializer.Deserialize<IpcRequest>(payload, JsonOptions);
                return (req, false, false, null);
            }
            catch
            {
                return (null, false, false, null);
            }
        }
        else
        {
            // Newline-delimited JSON fallback
            using var ms = new MemoryStream();
            ms.Write(header, 0, 4);
            byte[] single = new byte[1];
            bool hitNewline = false;
            while (ms.Length < MaxMessageBytes)
            {
                int n = await stream.ReadAsync(single.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }
                if (single[0] == (byte)'\n')
                {
                    hitNewline = true;
                    break;
                }
                if (single[0] != (byte)'\r')
                {
                    ms.WriteByte(single[0]);
                }
            }

            if (!hitNewline && ms.Length >= MaxMessageBytes)
            {
                return (null, true, true, $"Newline-delimited IPC request exceeded {MaxMessageBytes} bytes.");
            }

            try
            {
                var req = JsonSerializer.Deserialize<IpcRequest>(ms.ToArray(), JsonOptions);
                return (req, true, false, null);
            }
            catch
            {
                return (null, true, false, null);
            }
        }
    }

    internal static async Task WriteResponseFrameAsync(
        Stream stream,
        IpcResponse response,
        bool newlineMode,
        CancellationToken ct)
    {
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(response, JsonOptions);
        if (newlineMode)
        {
            byte[] framed = new byte[jsonBytes.Length + 1];
            Buffer.BlockCopy(jsonBytes, 0, framed, 0, jsonBytes.Length);
            framed[jsonBytes.Length] = (byte)'\n';
            await stream.WriteAsync(framed, ct).ConfigureAwait(false);
        }
        else
        {
            byte[] framed = new byte[4 + jsonBytes.Length];
            BinaryPrimitives.WriteInt32LittleEndian(framed.AsSpan(0, 4), jsonBytes.Length);
            Buffer.BlockCopy(jsonBytes, 0, framed, 4, jsonBytes.Length);
            await stream.WriteAsync(framed, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<int> ReadAtMostAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        int total = 0;
        while (total < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset + total, count - total), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return total;
            }
            total += n;
        }
        return total;
    }

    internal static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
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

        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _cts?.Dispose();
    }
}
