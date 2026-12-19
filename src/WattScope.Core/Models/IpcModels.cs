using WattScope.Core.Enums;

namespace WattScope.Core.Models;

public static class IpcCommands
{
    public const string GetLiveSnapshot = "GetLiveSnapshot";
    public const string GetCapabilityMatrix = "GetCapabilityMatrix";
    public const string GetRecentTimeline = "GetRecentTimeline";
    public const string GetAppEnergy = "GetAppEnergy";
    public const string ReloadConfig = "ReloadConfig";
    public const string TriggerTariffCheck = "TriggerTariffCheck";
    public const string SyncSmartMeterNow = "SyncSmartMeterNow";
    public const string SetSamplingProfile = "SetSamplingProfile";
    public const string SaveSmartMeterSecret = "SaveSmartMeterSecret";
    public const string ExportBackup = "ExportBackup";
    public const string GetServiceStatus = "GetServiceStatus";
    public const string TriggerIntegrityCheck = "TriggerIntegrityCheck";
    public const string PauseMonitoring = "PauseMonitoring";
    public const string ResumeMonitoring = "ResumeMonitoring";
    public const string ShutdownService = "ShutdownService";
}

public sealed record IpcRequest(
    string Command,
    string? PayloadJson = null,
    string CorrelationId = "");

public sealed record IpcResponse(
    bool Success,
    string? Error = null,
    string? PayloadJson = null,
    string CorrelationId = "");

public sealed record LiveSnapshotDto
{
    public required PowerBreakdown Breakdown { get; init; }
    public EnergyDeltaResult? LastEnergyDelta { get; init; }
    public double TodayEnergyKwh { get; init; }
    public decimal TodayCostVnd { get; init; }
    public double MonthEnergyKwh { get; init; }
    public decimal MonthCostVnd { get; init; }
    public PowerStateKind ActivePowerState { get; init; }
    public IReadOnlyList<AppEnergySample> TopApps { get; init; } = Array.Empty<AppEnergySample>();
    public TariffSchedule? ActiveTariff { get; init; }
    public SamplingPolicy SamplingPolicy { get; init; }
    public bool IsElevated { get; init; }
    public string CollectorMode { get; init; } = "UserMode";
    public string ServiceVersion { get; init; } = "1.0.0";
    public IReadOnlyList<SensorCapabilityEntry> Capabilities { get; init; } = Array.Empty<SensorCapabilityEntry>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public ServiceStatusDto? ServiceStatus { get; init; }
    public bool IsMonitoringPaused { get; init; } = false;
    public double TodayAvgWatts { get; init; } = 0.0;
    public double TodayPeakWatts { get; init; } = 0.0;
    public double SystemBackgroundWatts { get; init; } = 0.0;
    public double UnallocatedWatts { get; init; } = 0.0;
    public double ValidTelemetryHours { get; init; } = 0.0;
    public int ValidTelemetryDays { get; init; } = 0;
    public DateOnly? FirstTelemetryDateInCycle { get; init; } = null;
}

public sealed record ServiceStatusDto(
    string Mode,
    bool IsElevated,
    string DatabasePath,
    double UptimeSeconds,
    int ActiveSampleIntervalMs,
    DateTimeOffset? LastSampleUtc,
    long DbSizeBytes,
    IReadOnlyList<string> ActiveProviders,
    bool IsMonitoringPaused = false);

public sealed record SaveSmartMeterSecretRequest(
    string SecretKey,
    string SecretValue);

public sealed record ExportBackupRequest(
    string DestinationPath);
