using System.IO;
using System.Security.Principal;
using System.ServiceProcess;
using WattScope.Core.Constants;

namespace WattScope.BackgroundService;

public sealed class HostRuntimeOptions
{
    public bool IsServiceMode { get; init; }
    public bool IsPortable { get; init; }
    public bool IsElevated { get; init; }
    public string? ExplicitDataDir { get; init; }
    public string DataDirectory { get; init; } = string.Empty;
    public string DatabasePath { get; init; } = string.Empty;
    public string LogsDirectory { get; init; } = string.Empty;
    public string BackupsDirectory { get; init; } = string.Empty;
    public string SecretsFilePath { get; init; } = string.Empty;
    public string TariffCachePath { get; init; } = string.Empty;
    public string CalibrationFilePath { get; init; } = string.Empty;
    public string CleanShutdownMarkerPath { get; init; } = string.Empty;
    public string RuntimeStatePath { get; init; } = string.Empty;

    public static HostRuntimeOptions Parse(string[] args, bool? isWindowsServiceOverride = null)
    {
        bool forceUserMode = false;
        bool forceServiceMode = false;
        bool forcePortable = false;
        string? explicitDataDir = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--user-mode", StringComparison.OrdinalIgnoreCase))
            {
                forceUserMode = true;
            }
            else if (string.Equals(arg, "--service", StringComparison.OrdinalIgnoreCase))
            {
                forceServiceMode = true;
            }
            else if (string.Equals(arg, "--portable", StringComparison.OrdinalIgnoreCase))
            {
                forcePortable = true;
            }
            else if (string.Equals(arg, "--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                explicitDataDir = args[++i];
            }
            else if (arg.StartsWith("--data-dir=", StringComparison.OrdinalIgnoreCase))
            {
                explicitDataDir = arg["--data-dir=".Length..].Trim('"');
            }
        }

        bool isPortable = forcePortable || WattScopePaths.IsPortableMode();
        bool isServiceMode;
        if (isWindowsServiceOverride.HasValue)
        {
            isServiceMode = isWindowsServiceOverride.Value;
        }
        else if (forceUserMode)
        {
            isServiceMode = false;
        }
        else if (forceServiceMode)
        {
            isServiceMode = true;
        }
        else
        {
            isServiceMode = !Environment.UserInteractive;
        }

        string effectiveExplicitDir = !string.IsNullOrWhiteSpace(explicitDataDir)
            ? Path.GetFullPath(explicitDataDir)
            : (isPortable ? Path.Combine(AppContext.BaseDirectory, "data") : string.Empty);

        string dataDir = !string.IsNullOrWhiteSpace(effectiveExplicitDir)
            ? effectiveExplicitDir
            : WattScopePaths.ResolveDataDirectory(null, preferProgramData: isServiceMode);

        string secretsPath = isServiceMode
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                WattScopePaths.AppFolderName,
                WattScopePaths.SecretsFileName)
            : Path.Combine(dataDir, "user_" + WattScopePaths.SecretsFileName);

        return new HostRuntimeOptions
        {
            IsServiceMode = isServiceMode,
            IsPortable = isPortable,
            IsElevated = CheckIsElevated(),
            ExplicitDataDir = string.IsNullOrWhiteSpace(effectiveExplicitDir) ? null : effectiveExplicitDir,
            DataDirectory = dataDir,
            DatabasePath = Path.Combine(dataDir, WattScopePaths.DatabaseFileName),
            LogsDirectory = Path.Combine(dataDir, "logs"),
            BackupsDirectory = Path.Combine(dataDir, "backups"),
            SecretsFilePath = secretsPath,
            TariffCachePath = Path.Combine(dataDir, "tariff-cache.json"),
            CalibrationFilePath = Path.Combine(dataDir, "calibration.json"),
            CleanShutdownMarkerPath = Path.Combine(dataDir, "clean_shutdown.marker"),
            RuntimeStatePath = Path.Combine(dataDir, "runtime_state.json")
        };
    }

    public static bool IsWindowsServiceActiveOrStarting(string serviceName = PipeConstants.WindowsServiceName)
    {
        try
        {
            using var sc = new ServiceController(serviceName);
            var status = sc.Status;
            return status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending;
        }
        catch
        {
            // Service is not installed or SCM is inaccessible.
            return false;
        }
    }

    private static bool CheckIsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}

public sealed class SingleInstanceMutexGuard : IDisposable
{
    private readonly Mutex _mutex;
    private bool _ownsMutex;
    private bool _disposed;

    private SingleInstanceMutexGuard(Mutex mutex, bool ownsMutex)
    {
        _mutex = mutex;
        _ownsMutex = ownsMutex;
    }

    public bool IsAcquired => _ownsMutex;

    public static SingleInstanceMutexGuard TryAcquire(string mutexName = PipeConstants.BackgroundHostMutexName)
    {
        var mutex = new Mutex(initiallyOwned: false, name: mutexName);
        bool acquired;
        try
        {
            acquired = mutex.WaitOne(TimeSpan.Zero, exitContext: false);
        }
        catch (AbandonedMutexException)
        {
            // Previous process crashed without releasing mutex; ownership is now ours.
            acquired = true;
        }

        return new SingleInstanceMutexGuard(mutex, acquired);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        if (_ownsMutex)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if already released or different thread on abrupt shutdown.
            }
            _ownsMutex = false;
        }

        _mutex.Dispose();
    }
}
