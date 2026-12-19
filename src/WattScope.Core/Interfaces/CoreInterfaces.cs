using WattScope.Core.Enums;
using WattScope.Core.Models;

namespace WattScope.Core.Interfaces;

public interface IHardwareSensorProvider
{
    string Name { get; }
    int Priority { get; }
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SensorCapabilityEntry>> DiscoverCapabilitiesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TelemetrySample>> PollAsync(CancellationToken cancellationToken = default);
    Task HandleTopologyChangeAsync(CancellationToken cancellationToken = default);
}

public interface ITelemetryNormalizer
{
    NormalizationResult Normalize(
        IReadOnlyList<TelemetrySample> raw,
        TimeSpan sampleInterval,
        DateTimeOffset nowUtc);
}

public interface IPowerEstimator
{
    PowerBreakdown ComputePowerBreakdown(
        IReadOnlyList<TelemetrySample> normalized,
        PowerModelConfig config,
        CalibrationProfile? calibration = null);
}

public interface IEnergyIntegrator
{
    EnergyDeltaResult Integrate(PowerBreakdown current, double? externalCounterWh = null);
    EnergyGapRecord? OnPowerTransition(PowerTransitionKind kind, DateTimeOffset utc, long monotonicTicks);
    EnergyGapRecord? ReconcileStartupGap(DateTimeOffset? lastPersistedUtc, DateTimeOffset startupUtc, bool hadCleanShutdown);
}

public interface IBillingEngine
{
    BillingResult CalculateCost(BillingInput input);
}

public interface ITariffUpdater
{
    Task<TariffUpdateOutcome> CheckForUpdatesAsync(bool force, CancellationToken cancellationToken = default);
}

public interface ITelemetryDatabase
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<DatabaseIntegrityReport> RunIntegrityCheckAsync(CancellationToken cancellationToken = default);
    Task InsertSampleBatchAsync(
        IReadOnlyList<(PowerBreakdown Breakdown, EnergyDeltaResult Delta, decimal CostVnd, string TariffVersionId)> batch,
        CancellationToken cancellationToken = default);
    Task InsertAppSamplesAsync(IReadOnlyList<AppEnergySample> samples, CancellationToken cancellationToken = default);
    Task RecordGapAsync(EnergyGapRecord gap, CancellationToken cancellationToken = default);
    Task<DateTimeOffset?> GetLastSampleTimestampAsync(CancellationToken cancellationToken = default);
    Task<TimelineSeriesResult> GetTimelineAsync(TimelineQuery query, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AppEnergySample>> GetTopAppsAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, int limit = 20, CancellationToken cancellationToken = default);
    Task<TariffSchedule?> GetActiveTariffAsync(CancellationToken cancellationToken = default);
    Task SaveTariffAsync(TariffSchedule schedule, CancellationToken cancellationToken = default);
    Task<AppSettings> LoadSettingsAsync(CancellationToken cancellationToken = default);
    Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default);
    Task RunRetentionAndRollupAsync(DateTimeOffset nowUtc, AppSettings settings, CancellationToken cancellationToken = default);
    Task BackupDatabaseAsync(string destPath, CancellationToken cancellationToken = default);
    Task<DatabaseIntegrityReport> RestoreDatabaseAsync(string srcPath, CancellationToken cancellationToken = default);
    Task CheckpointWalAsync(CancellationToken cancellationToken = default);
    Task<TelemetryCoverageSummary?> GetTelemetryCoverageAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        TimeZoneInfo? timeZone = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<TelemetryCoverageSummary?>(null);
}

public interface ISmartMeterClient
{
    SmartMeterProviderType ProviderType { get; }
    Task<TelemetrySample> PollAsync(SmartMeterConfig config, CancellationToken cancellationToken = default);
    EnergyDeltaResult SyncOfflineEnergy(double? lastCounterWh, double? currentCounterWh, DateTimeOffset lastUtc, DateTimeOffset currentUtc);
}

public interface IAppEnergyProfiler
{
    Task<AppAttributionResult> SampleProcessesAsync(
        PowerBreakdown breakdown,
        TimeSpan delta,
        CancellationToken cancellationToken = default);
}

public interface ICalibrationService
{
    CalibrationSample ComputeCalibrationSample(
        PowerBreakdown estimatedBreakdown,
        double externalPcAcWatts,
        string workloadTag);

    CalibrationProfile UpdateProfile(
        CalibrationProfile? current,
        IReadOnlyList<CalibrationSample> samples);

    CalibrationProfile GetActiveProfile();
}

public interface INotificationService
{
    Task<IReadOnlyList<AlertNotification>> EvaluateAlertsAsync(
        PowerBreakdown breakdown,
        BillingResult? currentCycleBilling,
        IReadOnlyList<SensorCapabilityEntry> capabilities,
        AlertPolicy policy,
        CancellationToken cancellationToken = default);
}

public interface IWattScopeIpcClient : IAsyncDisposable
{
    Task<IpcResponse> SendAsync(IpcRequest request, CancellationToken cancellationToken = default);
    Task<LiveSnapshotDto?> GetLiveSnapshotAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SensorCapabilityEntry>> GetCapabilityMatrixAsync(CancellationToken cancellationToken = default);
    Task<TimelineSeriesResult?> GetRecentTimelineAsync(TimelineQuery query, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AppEnergySample>> GetAppEnergyAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default);
    Task<bool> ReloadConfigAsync(CancellationToken cancellationToken = default);
    Task<TariffUpdateOutcome?> TriggerTariffCheckAsync(CancellationToken cancellationToken = default);
    Task<bool> SyncSmartMeterNowAsync(CancellationToken cancellationToken = default);
    Task<bool> SetSamplingProfileAsync(SamplingPolicy policy, CancellationToken cancellationToken = default);
    Task<bool> SaveSmartMeterSecretAsync(string secretKey, string secretValue, CancellationToken cancellationToken = default);
    Task<bool> ExportBackupAsync(string destPath, CancellationToken cancellationToken = default);
    Task<ServiceStatusDto?> GetServiceStatusAsync(CancellationToken cancellationToken = default);
    Task<bool> PauseMonitoringAsync(CancellationToken cancellationToken = default);
    Task<bool> ResumeMonitoringAsync(CancellationToken cancellationToken = default);
    Task<bool> ShutdownServiceAsync(CancellationToken cancellationToken = default);
}

public interface IWattScopeIpcServer : IAsyncDisposable
{
    Task StartAsync(Func<IpcRequest, CancellationToken, Task<IpcResponse>> handler, CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
}
