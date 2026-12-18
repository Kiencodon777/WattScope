using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Serilog;
using WattScope.Core.Constants;

namespace WattScope.UI.Services;

public sealed class BackgroundHostLauncher : IDisposable
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStartPending = 0x00000002;
    private const uint ServiceRunning = 0x00000004;

    private Process? _ownedChildProcess;

    public bool IsWindowsServiceActiveOrStarting()
    {
        IntPtr scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            IntPtr svc = OpenServiceW(scm, PipeConstants.WindowsServiceName, ServiceQueryStatus);
            if (svc == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                if (QueryServiceStatus(svc, out var status))
                {
                    return status.dwCurrentState is ServiceRunning or ServiceStartPending;
                }
                return false;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static bool IsBackgroundHostMutexPresent()
    {
        try
        {
            if (Mutex.TryOpenExisting(PipeConstants.BackgroundHostMutexName, out var existing))
            {
                existing.Dispose();
                return true;
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Mutex exists in Session 0 / elevated context and cannot be opened directly -> host is running.
            return true;
        }
        catch
        {
        }
        return false;
    }

    public static async Task<bool> IsPipeReachableAsync(int timeoutMs = 350, CancellationToken ct = default)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(
                ".",
                PipeConstants.TelemetryPipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
            return pipe.IsConnected;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> EnsureCollectorRunningAsync(CancellationToken ct = default)
    {
        if (IsWindowsServiceActiveOrStarting())
        {
            Log.Information("Detected active Windows Service '{ServiceName}'. Skipping user-mode spawn.", PipeConstants.WindowsServiceName);
            return true;
        }

        if (IsBackgroundHostMutexPresent() || await IsPipeReachableAsync(350, ct).ConfigureAwait(false))
        {
            Log.Information("Detected active WattScope background host via mutex/pipe.");
            return true;
        }

        var exePath = ResolveBackgroundServiceExecutable();
        if (exePath is null)
        {
            Log.Warning("WattScope.BackgroundService.exe not found; UI running in read-only/offline database mode until collector starts.");
            return false;
        }

        try
        {
            var args = WattScopePaths.IsPortableMode()
                ? "--user-mode --portable"
                : "--user-mode";

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = args,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            _ownedChildProcess = Process.Start(psi);
            Log.Information("Launched WattScope.BackgroundService.exe ({Args}) PID={Pid}", args, _ownedChildProcess?.Id);

            // Wait briefly for the pipe to become ready
            for (int i = 0; i < 15; i++)
            {
                if (await IsPipeReachableAsync(250, ct).ConfigureAwait(false))
                {
                    return true;
                }
                await Task.Delay(200, ct).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to launch WattScope.BackgroundService.exe in user mode.");
            return false;
        }
    }

    private static string? ResolveBackgroundServiceExecutable()
    {
        var baseDir = AppContext.BaseDirectory;
        var direct = Path.Combine(baseDir, "WattScope.BackgroundService.exe");
        if (File.Exists(direct))
        {
            return direct;
        }

        // Dev-build layout fallback: src/WattScope.UI/bin/{Config}/net8.0-windows -> src/WattScope.BackgroundService/bin/{Config}/net8.0-windows
        try
        {
            var dir = new DirectoryInfo(baseDir);
            for (int depth = 0; depth < 6 && dir is not null; depth++)
            {
                var candidateRelease = Path.Combine(dir.FullName, "WattScope.BackgroundService", "bin", "Release", "net8.0-windows", "WattScope.BackgroundService.exe");
                if (File.Exists(candidateRelease))
                {
                    return candidateRelease;
                }
                var candidateDebug = Path.Combine(dir.FullName, "WattScope.BackgroundService", "bin", "Debug", "net8.0-windows", "WattScope.BackgroundService.exe");
                if (File.Exists(candidateDebug))
                {
                    return candidateDebug;
                }
                dir = dir.Parent;
            }
        }
        catch
        {
        }

        return null;
    }

    public void Dispose()
    {
        // Keep user-mode collector running independently if minimized/closed, or dispose Process handle cleanly.
        _ownedChildProcess?.Dispose();
        _ownedChildProcess = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);
}
