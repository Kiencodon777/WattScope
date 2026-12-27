using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Serilog;
using WattScope.Analytics;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Formatting;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.Core.Runtime;
using WattScope.Database;
using WattScope.EnergyEngine;
using WattScope.Hardware;
using WattScope.Notifications;
using WattScope.SmartMeter;
using WattScope.Telemetry;

namespace WattScope.BackgroundService;

public sealed class MonitoringHostedService : Microsoft.Extensions.Hosting.BackgroundService
{
    private static readonly TimeSpan BatchFlushInterval = TimeSpan.FromSeconds(5);
    private const int BatchFlushMaxCount = 10;
    private static readonly TimeSpan SummaryRefreshInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RollupAndCheckpointInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetentionInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan TariffCheckInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan TopologyFallbackInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AppSampleInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan AppPersistInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DbSizeCacheInterval = TimeSpan.FromSeconds(5);
    private const long WalTruncateThresholdBytes = 12L * 1024 * 1024;

    private readonly HostRuntimeOptions _options;
    private readonly IHardwareSensorProvider _hardwareProvider;
    private readonly ITelemetryNormalizer _normalizer;
    private readonly TopologyAndFaultTracker _topologyTracker;
    private readonly IPowerEstimator _powerEstimator;
    private readonly IBillingEngine _billingEngine;
    private readonly ITariffUpdater _tariffUpdater;
    private readonly ICalibrationService _calibrationService;
    private readonly ITelemetryDatabase _database;
    private readonly SmartMeterClientFactory _smartMeterFactory;
    private readonly ISmartMeterSecretStore _secretStore;
    private readonly IAppEnergyProfiler _appProfiler;
    private readonly PowerStateDetector _powerStateDetector;
    private readonly AnalyticsQueryService _analyticsQuery;
    private readonly INotificationService _notifications;
    private readonly IWattScopeIpcServer _ipcServer;
    private readonly SystemLifecycleMonitor _lifecycleMonitor;
    private readonly IHostApplicationLifetime? _hostLifetime;

    private readonly SemaphoreSlim _pipelineLock = new(1, 1);
    private readonly SemaphoreSlim _topologyRefreshGate = new(1, 1);
    private readonly List<(PowerBreakdown Breakdown, EnergyDeltaResult Delta, decimal CostVnd, string TariffVersionId)> _pendingSampleBatch = [];
    private readonly List<AppEnergySample> _pendingAppSamples = [];
    private readonly Dictionary<string, AppPersistAccumulator> _appPersistBuffer = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastAppPersistFlushUtc = DateTimeOffset.UtcNow;
    private readonly TimeZoneInfo _vietnamTz = EvnReferenceSeeds.GetVietnamTimeZone();

    internal event Action? ShutdownRequested;

    private IEnergyIntegrator _energyIntegrator;
    private AppSettings _settings = new();
    private TariffSchedule _activeTariff = EvnReferenceSeeds.CreateDecision2892ReferenceSeed();
    private CalibrationProfile? _activeCalibration;

    private DateTimeOffset _startedUtc;
    private DateTimeOffset _lastFlushUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastSummaryRefreshUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRollupCheckpointUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastRetentionUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastTariffCheckUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastTopologyFallbackUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastAppSampleUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastAppSampleRunUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSmartMeterPollUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastDbSizeCheckUtc = DateTimeOffset.MinValue;
    private long _cachedDbSizeBytes;
    private int _activeSampleIntervalMs = 1000;
    private readonly IReadOnlyList<string> _cachedProviderNames;

    private TelemetrySample? _latestSmartMeterSample;
    private double? _lastSmartMeterCounterWh;
    private DateTimeOffset? _lastSmartMeterCounterUtc;
    private bool _smartMeterOfflineSyncPending = true;

    private LiveSnapshotDto? _latestSnapshot;
    private ServiceStatusDto? _latestServiceStatus;
    private IReadOnlyList<SensorCapabilityEntry> _latestCapabilities = Array.Empty<SensorCapabilityEntry>();
    private IReadOnlyList<AppEnergySample> _latestTopApps = Array.Empty<AppEnergySample>();
    private AppAttributionResult? _latestAppResult;
    private double _todayEnergyKwh;
    private decimal _todayCostVnd;
    private double _todayAvgWatts;
    private double _todayPeakWatts;
    private DateOnly _todayDateVn;
    private double _monthEnergyKwh;
    private decimal _monthCostVnd;
    private double _validTelemetryHours;
    private int _validTelemetryDays;
    private DateOnly? _firstTelemetryDateInCycle;
    private DateOnly? _lastValidSampleDateVn;
    private BillingResult? _latestCycleBilling;
    private PowerStateKind _activePowerState = PowerStateKind.Unknown;
    private DateTimeOffset? _lastSampleUtc;
    private int _knownMonitorCount = -1;
    private int _topologyRefreshQueued;
    private int _topologyRefreshRunning;
    private CancellationToken _stoppingToken = CancellationToken.None;
    private volatile bool _stopped;
    private volatile bool _isSuspended;
    private volatile bool _isPaused;
    private DateTimeOffset? _pausedAtUtc;
    private bool _shutdownFlushed;
    private string? _integrityWarning;

    public MonitoringHostedService(
        HostRuntimeOptions options,
        IHardwareSensorProvider hardwareProvider,
        ITelemetryNormalizer normalizer,
        TopologyAndFaultTracker topologyTracker,
        IPowerEstimator powerEstimator,
        IBillingEngine billingEngine,
        ITariffUpdater tariffUpdater,
        ICalibrationService calibrationService,
        ITelemetryDatabase database,
        SmartMeterClientFactory smartMeterFactory,
        ISmartMeterSecretStore secretStore,
        IAppEnergyProfiler appProfiler,
        PowerStateDetector powerStateDetector,
        AnalyticsQueryService analyticsQuery,
        INotificationService notifications,
        IWattScopeIpcServer ipcServer,
        SystemLifecycleMonitor lifecycleMonitor,
        IHostApplicationLifetime? hostLifetime = null)
    {
        _options = options;
        _hardwareProvider = hardwareProvider;
        _normalizer = normalizer;
        _topologyTracker = topologyTracker;
        _powerEstimator = powerEstimator;
        _billingEngine = billingEngine;
        _tariffUpdater = tariffUpdater;
        _calibrationService = calibrationService;
        _database = database;
        _smartMeterFactory = smartMeterFactory;
        _secretStore = secretStore;
        _appProfiler = appProfiler;
        _powerStateDetector = powerStateDetector;
        _analyticsQuery = analyticsQuery;
        _notifications = notifications;
        _ipcServer = ipcServer;
        _lifecycleMonitor = lifecycleMonitor;
        _hostLifetime = hostLifetime;
        _todayDateVn = GetVietnamTodayDate(DateTimeOffset.UtcNow);
        _cachedProviderNames = _hardwareProvider is CompositeHardwareProvider comp
            ? comp.Providers.Select(p => p.Name).ToList()
            : [_hardwareProvider.Name];

        _energyIntegrator = new EnergyIntegrator(new EnergyIntegratorOptions
        {
            SamplingPolicy = SamplingPolicy.Sec1
        });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;
        _startedUtc = DateTimeOffset.UtcNow;
        _lastRollupCheckpointUtc = _startedUtc;
        _todayDateVn = GetVietnamTodayDate(_startedUtc);
        bool hadCleanShutdown = ConsumeCleanShutdownMarker();

        Log.Information(
            "Starting WattScope MonitoringHostedService. Mode={Mode}, Elevated={Elevated}, DataDir={DataDir}, CleanShutdownPrev={CleanShutdown}",
            GetCollectorModeLabel(),
            _options.IsElevated,
            _options.DataDirectory,
            hadCleanShutdown);

        // 1. Initialize SQLite database & run integrity check
        await _database.InitializeAsync(stoppingToken).ConfigureAwait(false);
        var integrity = await _database.RunIntegrityCheckAsync(stoppingToken).ConfigureAwait(false);
        if (!integrity.Passed || !string.IsNullOrWhiteSpace(integrity.BackupRestoredPath))
        {
            _integrityWarning = integrity.Detail;
            Log.Warning("Database integrity notice: Passed={Passed}, Detail={Detail}", integrity.Passed, integrity.Detail);
            if (_notifications is NotificationService notifSvc)
            {
                await notifSvc.NotifyDatabaseIntegrityAsync(integrity, _settings.Alerts, stoppingToken).ConfigureAwait(false);
            }
        }

        // 2. Load configuration, calibration, and active tariff
        _settings = await _database.LoadSettingsAsync(stoppingToken).ConfigureAwait(false);
        if (_notifications is NotificationService notifLanguageSvc)
        {
            notifLanguageSvc.SetLanguage(_settings.Language);
        }
        _activeCalibration = await GetActiveCalibrationSafeAsync(stoppingToken).ConfigureAwait(false);
        _activeTariff = await _database.GetActiveTariffAsync(stoppingToken).ConfigureAwait(false)
            ?? EvnReferenceSeeds.CreateDecision2892ReferenceSeed();

        _energyIntegrator = new EnergyIntegrator(new EnergyIntegratorOptions
        {
            SamplingPolicy = _settings.SamplingPolicy
        });
        Volatile.Write(ref _activeSampleIntervalMs, (int)SamplingPolicyHelper.GetInterval(_settings.SamplingPolicy).TotalMilliseconds);
        Volatile.Write(ref _latestServiceStatus, BuildServiceStatusUnsafe());

        LoadRuntimeState();

        // 3. Startup gap reconciliation
        var lastPersistedUtc = await _database.GetLastSampleTimestampAsync(stoppingToken).ConfigureAwait(false);
        var startupGap = _energyIntegrator.ReconcileStartupGap(lastPersistedUtc, _startedUtc, hadCleanShutdown);
        if (startupGap is not null)
        {
            await _database.RecordGapAsync(startupGap, stoppingToken).ConfigureAwait(false);
            Log.Information("Recorded startup gap: {Reason} ({Start} -> {End})", startupGap.Reason, startupGap.StartUtc, startupGap.EndUtc);
        }

        // 4. Initialize hardware providers and capture initial snapshot + capabilities in a single poll
        try
        {
            await _hardwareProvider.InitializeAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Hardware provider initialization reported a non-fatal error; continuing with available sensors.");
        }

        // 5. Capture initial sample + capabilities and open IPC pipe promptly
        await RunSamplingCycleSafeAsync(SamplingPolicyHelper.GetInterval(_settings.SamplingPolicy), stoppingToken).ConfigureAwait(false);
        if (Volatile.Read(ref _latestCapabilities).Count == 0)
        {
            try
            {
                var caps = await _hardwareProvider.DiscoverCapabilitiesAsync(stoppingToken).ConfigureAwait(false);
                Volatile.Write(ref _latestCapabilities, caps);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "Initial capability discovery failed.");
            }
        }
        Volatile.Write(ref _knownMonitorCount, Volatile.Read(ref _latestCapabilities).Count(c => c.Category == ComponentCategory.Monitor));
        await RefreshPeriodSummariesAsync(stoppingToken).ConfigureAwait(false);
        await FlushPendingBatchesSafeAsync(stoppingToken).ConfigureAwait(false);

        // Compact transient startup WMI/LHM/SQLite allocations once before steady-state loop
        var startupTrim = MemoryTrimmer.TrimWorkingSet(compactGc: true);
        Log.Information(
            "Post-startup WorkingSet trim: Succeeded={Succeeded}, Before={BeforeMb:F1} MB, After={AfterMb:F1} MB, Private={PrivMb:F1} MB",
            startupTrim.Succeeded,
            startupTrim.WorkingSetBeforeBytes / (1024.0 * 1024.0),
            startupTrim.WorkingSetAfterBytes / (1024.0 * 1024.0),
            startupTrim.PrivateMemoryBytes / (1024.0 * 1024.0));

        // 6. Hook power & device topology lifecycle monitors
        _lifecycleMonitor.PowerModeChanged += OnPowerModeChanged;
        _lifecycleMonitor.DeviceTopologyChanged += OnDeviceTopologyChanged;
        _lifecycleMonitor.Start();

        // 7. Start Named Pipes IPC Server
        await _ipcServer.StartAsync(HandleIpcRequestAsync, stoppingToken).ConfigureAwait(false);
        Log.Information("NamedPipeIpcServer listening on pipe '{PipeName}'", PipeConstants.TelemetryPipeName);

        // 8. Non-blocking startup tariff check if stale (> 24h) or unverified
        if (!_activeTariff.VerifiedFromOfficialWeb || (_startedUtc - _activeTariff.FetchedUtc) > TariffCheckInterval)
        {
            _ = Task.Run(() => RunTariffCheckSafeAsync(force: false, stoppingToken), stoppingToken);
        }
        else
        {
            _lastTariffCheckUtc = _startedUtc;
        }

        // 9. Main monitoring loop
        while (!stoppingToken.IsCancellationRequested)
        {
            var interval = SamplingPolicyHelper.GetInterval(
                _settings.SamplingPolicy,
                _activePowerState is PowerStateKind.Idle or PowerStateKind.SleepOrStandby);

            try
            {
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            if (_isSuspended || _isPaused)
            {
                continue;
            }

            await RunSamplingCycleSafeAsync(interval, stoppingToken).ConfigureAwait(false);

            var now = DateTimeOffset.UtcNow;

            if (_pendingSampleBatch.Count >= BatchFlushMaxCount || (now - _lastFlushUtc) >= BatchFlushInterval)
            {
                await FlushPendingBatchesSafeAsync(stoppingToken).ConfigureAwait(false);
            }

            if ((now - _lastSummaryRefreshUtc) >= SummaryRefreshInterval)
            {
                await RefreshPeriodSummariesAsync(stoppingToken).ConfigureAwait(false);
                await EvaluateAlertsSafeAsync(stoppingToken).ConfigureAwait(false);
            }

            if ((now - _lastRollupCheckpointUtc) >= RollupAndCheckpointInterval)
            {
                await RunIncrementalRollupAndPassiveCheckpointSafeAsync(now, stoppingToken).ConfigureAwait(false);
            }

            if (_lastRetentionUtc == DateTimeOffset.MinValue && (now - _startedUtc) >= TimeSpan.FromSeconds(30) ||
                _lastRetentionUtc != DateTimeOffset.MinValue && (now - _lastRetentionUtc) >= RetentionInterval)
            {
                await RunRetentionSafeAsync(now, stoppingToken).ConfigureAwait(false);
            }

            if (_lastTariffCheckUtc != DateTimeOffset.MinValue && (now - _lastTariffCheckUtc) >= TariffCheckInterval)
            {
                _lastTariffCheckUtc = now;
                _ = Task.Run(() => RunTariffCheckSafeAsync(force: false, stoppingToken), stoppingToken);
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Log.Information("Stopping WattScope MonitoringHostedService...");
        _stopped = true;

        _lifecycleMonitor.PowerModeChanged -= OnPowerModeChanged;
        _lifecycleMonitor.DeviceTopologyChanged -= OnDeviceTopologyChanged;

        try
        {
            await _ipcServer.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error stopping IPC server.");
        }

        await _pipelineLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await ExecuteCleanShutdownFlushUnsafeAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error during final database flush on shutdown.");
        }
        finally
        {
            _pipelineLock.Release();
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        if (_hardwareProvider is IDisposable dispHw)
        {
            dispHw.Dispose();
        }
        _lifecycleMonitor.Dispose();
        await _smartMeterFactory.DisposeAsync().ConfigureAwait(false);
        if (_tariffUpdater is IDisposable dispTariff)
        {
            dispTariff.Dispose();
        }
        if (_database is IAsyncDisposable asyncDb)
        {
            await asyncDb.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task RunSamplingCycleSafeAsync(TimeSpan configuredInterval, CancellationToken ct)
    {
        try
        {
            await _pipelineLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_isPaused || _isSuspended)
                {
                    return;
                }

                var nowUtc = DateTimeOffset.UtcNow;
                var vnToday = GetVietnamTodayDate(nowUtc);
                if (vnToday != _todayDateVn)
                {
                    _todayDateVn = vnToday;
                    _todayPeakWatts = 0.0;
                    _todayAvgWatts = 0.0;
                    _todayEnergyKwh = 0.0;
                    _todayCostVnd = 0m;
                }

                // Poll hardware providers with fault isolation
                IReadOnlyList<TelemetrySample> hardwareSamples;
                try
                {
                    hardwareSamples = await _hardwareProvider.PollAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Hardware provider poll failed in sampling cycle; continuing with degraded sample set.");
                    hardwareSamples = Array.Empty<TelemetrySample>();
                }

                var combinedRaw = new List<TelemetrySample>(hardwareSamples.Count + 1);
                combinedRaw.AddRange(hardwareSamples);

                // Poll smart meter if enabled and due
                var meterSample = await PollSmartMeterIfDueUnsafeAsync(nowUtc, ct).ConfigureAwait(false);
                if (meterSample is not null)
                {
                    combinedRaw.Add(meterSample);
                }

                // Normalize telemetry
                var normalized = _normalizer.Normalize(combinedRaw, configuredInterval, nowUtc);
                Volatile.Write(ref _latestCapabilities, normalized.Capabilities);

                // Topology change & 30s fallback check (always executed off-lock to prevent 2.5s stalls)
                try
                {
                    var topoDiff = _topologyTracker.Update(normalized.Samples);
                    if (topoDiff.HasTopologyChange)
                    {
                        Log.Information(
                            "Hardware topology change detected: +{Added} -{Removed}",
                            topoDiff.AddedDeviceIds.Count,
                            topoDiff.RemovedDeviceIds.Count);
                        TriggerTopologyRefreshOffLock("TopologyTracker");
                    }
                    else if ((nowUtc - _lastTopologyFallbackUtc) >= TopologyFallbackInterval)
                    {
                        _lastTopologyFallbackUtc = nowUtc;
                        int monitorCount = normalized.Capabilities.Count(c => c.Category == ComponentCategory.Monitor);
                        int knownCount = Volatile.Read(ref _knownMonitorCount);
                        if (knownCount >= 0 && monitorCount != knownCount)
                        {
                            Volatile.Write(ref _knownMonitorCount, monitorCount);
                            TriggerTopologyRefreshOffLock("MonitorCountFallback");
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Debug(ex, "Topology tracking step failed in sampling cycle.");
                }

                // Compute PowerBreakdown
                var breakdown = _powerEstimator.ComputePowerBreakdown(normalized.Samples, _settings.PowerModel, _activeCalibration);

                // Determine external counter Wh (only when SmartMeter active in HardwareMeasurement mode)
                double? externalCounterWh = null;
                if (_settings.PowerModel.OperatingMode == OperatingMode.HardwareMeasurement &&
                    meterSample is { Status: SensorStatus.Ok, CumulativeEnergyWh: double meterWh })
                {
                    externalCounterWh = meterWh;
                }

                // Integrate energy
                var delta = _energyIntegrator.Integrate(breakdown, externalCounterWh);
                if (delta.GapRecord is not null)
                {
                    try
                    {
                        await _database.RecordGapAsync(delta.GapRecord, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Failed to record energy gap in SQLite; sampling continues.");
                    }
                }

                // Incremental cost estimation for raw sample row
                decimal stepCostVnd = ComputeIncrementalSampleCostVnd(delta.DeltaKwh);

                _todayEnergyKwh += delta.DeltaKwh;
                _todayCostVnd += stepCostVnd;
                _monthEnergyKwh += delta.DeltaKwh;
                _monthCostVnd += stepCostVnd;
                _lastSampleUtc = breakdown.TimestampUtc;
                if (delta.IntegrationMethod != IntegrationMethod.GapSkipped)
                {
                    if (delta.DeltaTimeSeconds > 0 && double.IsFinite(delta.DeltaTimeSeconds))
                    {
                        _validTelemetryHours += delta.DeltaTimeSeconds / 3600.0;
                    }
                    _firstTelemetryDateInCycle ??= vnToday;
                    if (_lastValidSampleDateVn != vnToday)
                    {
                        if (_validTelemetryDays == 0 || _lastValidSampleDateVn.HasValue)
                        {
                            _validTelemetryDays++;
                        }
                        _lastValidSampleDateVn = vnToday;
                    }
                }

                if (double.IsFinite(breakdown.PTotalWatts) && breakdown.PTotalWatts >= 0.0)
                {
                    _todayPeakWatts = Math.Max(_todayPeakWatts, breakdown.PTotalWatts);
                }

                // App energy profiler & power state detection (throttled to 3s cadence to reduce Process.GetProcesses() overhead)
                if (_lastAppSampleRunUtc == DateTimeOffset.MinValue || (nowUtc - _lastAppSampleRunUtc) >= AppSampleInterval)
                {
                    var appDelta = nowUtc - _lastAppSampleUtc;
                    if (appDelta <= TimeSpan.Zero || appDelta > TimeSpan.FromMinutes(1))
                    {
                        appDelta = configuredInterval;
                    }
                    _lastAppSampleUtc = nowUtc;
                    _lastAppSampleRunUtc = nowUtc;

                    try
                    {
                        var appResult = await _appProfiler.SampleProcessesAsync(breakdown, appDelta, ct).ConfigureAwait(false);
                        _latestAppResult = appResult;
                        var topApps = appResult.Apps.Take(20).ToList();
                        Volatile.Write(ref _latestTopApps, topApps);
                        foreach (var app in appResult.Apps.Where(a => a.AttributedWatts >= 0.05 || a.EnergyWh > 0.0).Take(25))
                        {
                            AccumulateAppSampleForPersistenceUnsafe(app);
                        }
                        if ((nowUtc - _lastAppPersistFlushUtc) >= AppPersistInterval)
                        {
                            DrainAppPersistBufferUnsafe(nowUtc);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Debug(ex, "AppEnergyProfiler cycle skipped.");
                    }
                }

                try
                {
                    _activePowerState = _powerStateDetector.Update(breakdown, _latestAppResult);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Debug(ex, "PowerStateDetector update skipped.");
                }

                // Buffer raw sample
                _pendingSampleBatch.Add((breakdown, delta, stepCostVnd, _activeTariff.VersionId));

                // Publish immutable status + live snapshot atomically via Volatile.Write
                var status = BuildServiceStatusUnsafe();
                Volatile.Write(ref _latestServiceStatus, status);
                Volatile.Write(ref _latestSnapshot, BuildSnapshotUnsafe(breakdown, delta, status));
            }
            finally
            {
                _pipelineLock.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error in monitoring sampling cycle.");
        }
    }

    private async Task<TelemetrySample?> PollSmartMeterIfDueUnsafeAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (!_settings.SmartMeter.Enabled)
        {
            _latestSmartMeterSample = null;
            return null;
        }

        var pollPeriod = TimeSpan.FromSeconds(Math.Max(1, _settings.SmartMeter.PollIntervalSeconds));
        if (_latestSmartMeterSample is not null && (nowUtc - _lastSmartMeterPollUtc) < pollPeriod)
        {
            return _latestSmartMeterSample;
        }

        _lastSmartMeterPollUtc = nowUtc;
        try
        {
            var client = _smartMeterFactory.GetClient(_settings.SmartMeter.ProviderType);
            var sample = await client.PollAsync(_settings.SmartMeter, ct).ConfigureAwait(false);
            _latestSmartMeterSample = sample;

            if (sample.Status == SensorStatus.Ok && sample.CumulativeEnergyWh is double currWh)
            {
                if (_smartMeterOfflineSyncPending && _lastSmartMeterCounterWh.HasValue && _lastSmartMeterCounterUtc.HasValue)
                {
                    var offlineDelta = client.SyncOfflineEnergy(
                        _lastSmartMeterCounterWh,
                        currWh,
                        _lastSmartMeterCounterUtc.Value,
                        sample.TimestampUtc);

                    if (offlineDelta.GapRecord is not null)
                    {
                        await _database.RecordGapAsync(offlineDelta.GapRecord, ct).ConfigureAwait(false);
                    }
                    else if (offlineDelta.DeltaKwh > 0)
                    {
                        var syncStartUtc = _lastSmartMeterCounterUtc.Value;
                        var syncEndUtc = sample.TimestampUtc;
                        double offlineAvgWatts = offlineDelta.DeltaTimeSeconds > 0.0
                            ? offlineDelta.DeltaKwh * 3_600_000.0 / offlineDelta.DeltaTimeSeconds
                            : (sample.PowerWatts ?? 0.0);
                        if (!double.IsFinite(offlineAvgWatts) || offlineAvgWatts < 0.0)
                        {
                            offlineAvgWatts = 0.0;
                        }

                        var offlineBreakdown = new PowerBreakdown
                        {
                            TimestampUtc = syncEndUtc,
                            MonotonicTicks = sample.MonotonicTicks,
                            PDcWatts = 0.0,
                            PPcAcWatts = _settings.SmartMeter.PlugScope == SmartMeterPlugScope.PcAcOnly ? Math.Round(offlineAvgWatts, 3) : 0.0,
                            PPsuLossWatts = 0.0,
                            PMonitorsWatts = 0.0,
                            PExternalWatts = 0.0,
                            PTotalWatts = Math.Round(offlineAvgWatts, 3),
                            PsuEfficiency = 0.85,
                            PsuLoadFraction = 0.0,
                            OperatingMode = _settings.PowerModel.OperatingMode,
                            DeduplicationNotes =
                            [
                                $"SmartMeterOfflineSync reconciled {offlineDelta.DeltaKwh:F6} kWh over window [{syncStartUtc:O}, {syncEndUtc:O}]."
                            ],
                            ComponentSamples = [sample],
                            OverallMeasurementType = MeasurementType.ExternalMeasured,
                            OverallConfidence = sample.Confidence
                        };

                        decimal offlineCostVnd = ComputeIncrementalSampleCostVnd(offlineDelta.DeltaKwh);
                        _todayEnergyKwh += offlineDelta.DeltaKwh;
                        _todayCostVnd += offlineCostVnd;
                        _monthEnergyKwh += offlineDelta.DeltaKwh;
                        _monthCostVnd += offlineCostVnd;

                        await _database.InsertSampleBatchAsync(
                            [(offlineBreakdown, offlineDelta, offlineCostVnd, _activeTariff.VersionId)],
                            ct).ConfigureAwait(false);

                        // Re-baseline EnergyIntegrator so the current cycle's Integrate(breakdown, currWh)
                        // sets currWh as the fresh counter baseline without double-counting offlineDelta.
                        _energyIntegrator = new EnergyIntegrator(new EnergyIntegratorOptions
                        {
                            SamplingPolicy = _settings.SamplingPolicy
                        });

                        Log.Information(
                            "SmartMeterOfflineSync persisted +{DeltaKwh:F6} kWh ({CostVnd:N0} VND) across [{Start:O} .. {End:O}]",
                            offlineDelta.DeltaKwh,
                            offlineCostVnd,
                            syncStartUtc,
                            syncEndUtc);
                    }
                }

                _smartMeterOfflineSyncPending = false;
                _lastSmartMeterCounterWh = currWh;
                _lastSmartMeterCounterUtc = sample.TimestampUtc;
            }
            else if (sample.Status != SensorStatus.Ok)
            {
                _smartMeterOfflineSyncPending = true;
            }

            return sample;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _smartMeterOfflineSyncPending = true;
            Log.Warning(ex, "SmartMeter poll failed.");
            return null;
        }
    }

    private void TriggerTopologyRefreshOffLock(string reason)
    {
        if (_stopped || _stoppingToken.IsCancellationRequested)
        {
            return;
        }

        Interlocked.Exchange(ref _topologyRefreshQueued, 1);
        if (Interlocked.CompareExchange(ref _topologyRefreshRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                while (Interlocked.Exchange(ref _topologyRefreshQueued, 0) == 1)
                {
                    if (_stopped || _stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }

                    await _topologyRefreshGate.WaitAsync(_stoppingToken).ConfigureAwait(false);
                    try
                    {
                        await _hardwareProvider.HandleTopologyChangeAsync(_stoppingToken).ConfigureAwait(false);
                        var caps = await _hardwareProvider.DiscoverCapabilitiesAsync(_stoppingToken).ConfigureAwait(false);
                        Volatile.Write(ref _latestCapabilities, caps);
                        Volatile.Write(ref _knownMonitorCount, caps.Count(c => c.Category == ComponentCategory.Monitor));
                        Log.Information("Hardware topology refreshed off-lock ({Reason}); discovered {Count} capabilities.", reason, caps.Count);
                    }
                    catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "HandleTopologyChangeAsync failed ({Reason}).", reason);
                    }
                    finally
                    {
                        _topologyRefreshGate.Release();
                    }
                }
            }
            catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested)
            {
            }
            finally
            {
                Interlocked.Exchange(ref _topologyRefreshRunning, 0);
                if (Volatile.Read(ref _topologyRefreshQueued) == 1 && !_stopped && !_stoppingToken.IsCancellationRequested)
                {
                    TriggerTopologyRefreshOffLock("Coalesced");
                }
            }
        }, CancellationToken.None);
    }

    private async Task FlushPendingBatchesSafeAsync(CancellationToken ct)
    {
        try
        {
            await _pipelineLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await FlushPendingBatchesUnsafeAsync(ct, forceDrainAppBuffer: false).ConfigureAwait(false);
            }
            finally
            {
                _pipelineLock.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to flush telemetry batches to SQLite.");
        }
    }

    private async Task FlushPendingBatchesUnsafeAsync(CancellationToken ct, bool forceDrainAppBuffer = false)
    {
        if (_pendingSampleBatch.Count > 0)
        {
            var copy = _pendingSampleBatch.ToList();
            await _database.InsertSampleBatchAsync(copy, ct).ConfigureAwait(false);
            _pendingSampleBatch.Clear();
        }

        if (forceDrainAppBuffer)
        {
            DrainAppPersistBufferUnsafe(DateTimeOffset.UtcNow);
        }
        if (_pendingAppSamples.Count > 0)
        {
            var appCopy = _pendingAppSamples.ToList();
            await _database.InsertAppSamplesAsync(appCopy, ct).ConfigureAwait(false);
            _pendingAppSamples.Clear();
        }

        if (_lastSmartMeterCounterWh.HasValue)
        {
            SaveRuntimeStateUnsafe();
        }
        _lastFlushUtc = DateTimeOffset.UtcNow;
    }

    private async Task RefreshPeriodSummariesAsync(CancellationToken ct)
    {
        try
        {
            var todayReport = await _analyticsQuery.GetTodayReportAsync(_settings, cancellationToken: ct).ConfigureAwait(false);
            var cycleReport = await _analyticsQuery.GetBillingCycleReportAsync(_settings, cancellationToken: ct).ConfigureAwait(false);

            await _pipelineLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var vnToday = GetVietnamTodayDate(DateTimeOffset.UtcNow);
                if (vnToday != _todayDateVn)
                {
                    _todayDateVn = vnToday;
                    _todayPeakWatts = 0.0;
                    _todayAvgWatts = 0.0;
                }

                // Include unflushed pending deltas so live counters never jump backwards
                double pendingKwh = _pendingSampleBatch.Sum(x => x.Delta.DeltaKwh);
                decimal pendingCost = _pendingSampleBatch.Sum(x => x.CostVnd);
                double pendingPeakWatts = _pendingSampleBatch.Count > 0
                    ? _pendingSampleBatch.Max(x => x.Breakdown.PTotalWatts)
                    : 0.0;
                double pendingAvgWatts = _pendingSampleBatch.Count > 0
                    ? _pendingSampleBatch.Average(x => x.Breakdown.PTotalWatts)
                    : 0.0;
                double pendingValidHours = _pendingSampleBatch
                    .Where(x => x.Delta.IntegrationMethod != IntegrationMethod.GapSkipped &&
                                x.Delta.DeltaTimeSeconds > 0 &&
                                double.IsFinite(x.Delta.DeltaTimeSeconds))
                    .Sum(x => x.Delta.DeltaTimeSeconds) / 3600.0;
                bool hasPendingValidSample = _pendingSampleBatch.Any(x => x.Delta.IntegrationMethod != IntegrationMethod.GapSkipped);

                _todayEnergyKwh = todayReport.Timeline.TotalEnergyKwh + pendingKwh;
                _todayCostVnd = todayReport.Billing.TotalCostIncVatVnd + pendingCost;
                _todayPeakWatts = Math.Max(_todayPeakWatts, Math.Max(todayReport.Timeline.PeakWatts, pendingPeakWatts));
                _todayAvgWatts = todayReport.Timeline.AvgWatts > 0.0 ? todayReport.Timeline.AvgWatts : pendingAvgWatts;
                _monthEnergyKwh = cycleReport.Timeline.TotalEnergyKwh + pendingKwh;
                _monthCostVnd = cycleReport.Billing.TotalCostIncVatVnd + pendingCost;
                _validTelemetryHours = Math.Max(0.0, cycleReport.ValidTelemetryHours + pendingValidHours);
                _firstTelemetryDateInCycle = cycleReport.FirstTelemetryDateInCycle
                    ?? _firstTelemetryDateInCycle
                    ?? (hasPendingValidSample ? vnToday : null);
                _validTelemetryDays = Math.Max(
                    cycleReport.ValidTelemetryDays,
                    _firstTelemetryDateInCycle.HasValue ? 1 : 0);
                if (hasPendingValidSample)
                {
                    _lastValidSampleDateVn = vnToday;
                }

                Volatile.Write(ref _latestCycleBilling, cycleReport.Billing);
                _lastSummaryRefreshUtc = DateTimeOffset.UtcNow;

                var existingSnap = Volatile.Read(ref _latestSnapshot);
                if (existingSnap is not null)
                {
                    var updatedSnap = existingSnap with
                    {
                        TodayEnergyKwh = Math.Round(_todayEnergyKwh, 6),
                        TodayCostVnd = Math.Round(_todayCostVnd, 0, MidpointRounding.AwayFromZero),
                        MonthEnergyKwh = Math.Round(_monthEnergyKwh, 6),
                        MonthCostVnd = Math.Round(_monthCostVnd, 0, MidpointRounding.AwayFromZero),
                        TodayAvgWatts = Math.Round(_todayAvgWatts, 2),
                        TodayPeakWatts = Math.Round(_todayPeakWatts, 2),
                        ValidTelemetryHours = Math.Round(_validTelemetryHours, 3),
                        ValidTelemetryDays = _validTelemetryDays,
                        FirstTelemetryDateInCycle = _firstTelemetryDateInCycle
                    };
                    Volatile.Write(ref _latestSnapshot, updatedSnap);
                }
            }
            finally
            {
                _pipelineLock.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to refresh period analytics summaries.");
        }
    }

    private async Task EvaluateAlertsSafeAsync(CancellationToken ct)
    {
        try
        {
            var snapshot = Volatile.Read(ref _latestSnapshot);
            if (snapshot is null)
            {
                return;
            }

            var alerts = await _notifications.EvaluateAlertsAsync(
                snapshot.Breakdown,
                Volatile.Read(ref _latestCycleBilling),
                Volatile.Read(ref _latestCapabilities),
                _settings.Alerts,
                ct).ConfigureAwait(false);

            foreach (var alert in alerts)
            {
                Log.Information("Alert fired [{Severity}] {Kind}: {Title} — {Message}", alert.Severity, alert.Kind, alert.Title, alert.Message);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Alert evaluation failed.");
        }
    }

    private async Task RunIncrementalRollupAndPassiveCheckpointSafeAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        _lastRollupCheckpointUtc = nowUtc;
        try
        {
            if (_database is SqliteTelemetryDatabase sqliteDb)
            {
                await sqliteDb.MaterializeIncrementalRollupsAsync(nowUtc, ct).ConfigureAwait(false);
                var walPath = _options.DatabasePath + "-wal";
                if (File.Exists(walPath) && new FileInfo(walPath).Length >= WalTruncateThresholdBytes)
                {
                    await sqliteDb.CheckpointWalAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await RunPassiveWalCheckpointAsync(ct).ConfigureAwait(false);
                }
            }

            MemoryTrimmer.TrimWorkingSet(compactGc: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Periodic incremental rollup / passive WAL checkpoint failed.");
        }
    }

    private async Task RunPassiveWalCheckpointAsync(CancellationToken ct)
    {
        if (!File.Exists(_options.DatabasePath))
        {
            return;
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _options.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 5
        };

        await using var conn = new SqliteConnection(builder.ToString());
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE); PRAGMA shrink_memory;";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task RunRetentionSafeAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        try
        {
            await _database.RunRetentionAndRollupAsync(nowUtc, _settings, ct).ConfigureAwait(false);
            if (_database is SqliteTelemetryDatabase sqliteDb)
            {
                var (beforeBytes, afterBytes, ranVacuum) = await sqliteDb.CompactDatabaseAsync(fullVacuum: false, ct).ConfigureAwait(false);
                if (ranVacuum || afterBytes < beforeBytes)
                {
                    Log.Information(
                        "SQLite compaction completed: Before={BeforeMb:F1} MB, After={AfterMb:F1} MB, FullVacuum={RanVacuum}",
                        beforeBytes / (1024.0 * 1024.0),
                        afterBytes / (1024.0 * 1024.0),
                        ranVacuum);
                }
            }
            MemoryTrimmer.TrimWorkingSet(compactGc: true);
            _lastRetentionUtc = nowUtc;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Database retention and rollup failed.");
            _lastRetentionUtc = nowUtc;
        }
    }

    private void AccumulateAppSampleForPersistenceUnsafe(AppEnergySample sample)
    {
        if (!_appPersistBuffer.TryGetValue(sample.ProcessName, out var acc))
        {
            acc = new AppPersistAccumulator(sample.ProcessName);
            _appPersistBuffer[sample.ProcessName] = acc;
        }
        acc.Add(sample);
    }

    private void DrainAppPersistBufferUnsafe(DateTimeOffset nowUtc)
    {
        if (_appPersistBuffer.Count == 0)
        {
            _lastAppPersistFlushUtc = nowUtc;
            return;
        }

        foreach (var acc in _appPersistBuffer.Values)
        {
            _pendingAppSamples.Add(acc.ToAggregatedSample());
        }
        _appPersistBuffer.Clear();
        _lastAppPersistFlushUtc = nowUtc;
    }

    private sealed class AppPersistAccumulator(string processName)
    {
        private readonly string _processName = processName;
        private DateTimeOffset _lastTs;
        private int _lastPid;
        private double _cpuSum;
        private double _gpuSum;
        private double _diskSum;
        private double _memSum;
        private double _wattsSum;
        private double _energyWhSum;
        private int _count;

        public void Add(AppEnergySample sample)
        {
            _lastTs = sample.TimestampUtc;
            _lastPid = sample.Pid;
            _cpuSum += sample.CpuPercent;
            _gpuSum += sample.GpuPercent;
            _diskSum += sample.DiskBytesPerSec;
            _memSum += sample.MemoryMb;
            _wattsSum += sample.AttributedWatts;
            _energyWhSum += sample.EnergyWh;
            _count++;
        }

        public AppEnergySample ToAggregatedSample()
        {
            double n = Math.Max(1, _count);
            return new AppEnergySample(
                _lastTs,
                _processName,
                _lastPid,
                _cpuSum / n,
                _gpuSum / n,
                _diskSum / n,
                _memSum / n,
                _wattsSum / n,
                _energyWhSum);
        }
    }

    private async Task<TariffUpdateOutcome> RunTariffCheckSafeAsync(bool force, CancellationToken ct)
    {
        try
        {
            var outcome = await _tariffUpdater.CheckForUpdatesAsync(force, ct).ConfigureAwait(false);
            _lastTariffCheckUtc = outcome.CheckedUtc;

            if (outcome.Schedule is not null && outcome.Status == TariffUpdateStatus.Updated)
            {
                await _database.SaveTariffAsync(outcome.Schedule, ct).ConfigureAwait(false);
                _activeTariff = outcome.Schedule;
                if (_notifications is NotificationService notifSvc)
                {
                    await notifSvc.NotifyTariffUpdatedAsync(outcome, _settings.Alerts, ct).ConfigureAwait(false);
                }
                Log.Information("Tariff updated to {VersionId} from {Url}", outcome.Schedule.VersionId, outcome.SourceUrl);
            }
            else
            {
                Log.Information("Tariff check completed: Status={Status}, Msg={Message}", outcome.Status, outcome.Message);
            }

            return outcome;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Tariff update check failed.");
            return new TariffUpdateOutcome(
                TariffUpdateStatus.Failed,
                _activeTariff,
                _activeTariff.SourceUrl,
                ex.Message,
                DateTimeOffset.UtcNow);
        }
    }

    private async Task<IpcResponse> HandleIpcRequestAsync(IpcRequest request, CancellationToken ct)
    {
        var cmd = request.Command?.Trim() ?? string.Empty;
        var corrId = request.CorrelationId;

        switch (cmd)
        {
            case IpcCommands.GetLiveSnapshot:
            {
                var snap = Volatile.Read(ref _latestSnapshot);
                if (snap is null)
                {
                    return new IpcResponse(false, "Initial telemetry snapshot not yet ready.", null, corrId);
                }

                return OkJson(snap, corrId);
            }

            case IpcCommands.GetCapabilityMatrix:
            {
                var caps = Volatile.Read(ref _latestCapabilities);
                return OkJson(caps, corrId);
            }

            case IpcCommands.GetRecentTimeline:
            {
                TimelineQuery? query = null;
                if (!string.IsNullOrWhiteSpace(request.PayloadJson))
                {
                    query = JsonSerializer.Deserialize<TimelineQuery>(request.PayloadJson, NamedPipeIpcServer.JsonOptions);
                }

                query ??= new TimelineQuery(
                    DateTimeOffset.UtcNow.AddHours(-1),
                    DateTimeOffset.UtcNow,
                    TimelineResolution.Raw,
                    2000);

                var result = await _database.GetTimelineAsync(query, ct).ConfigureAwait(false);
                return OkJson(result, corrId);
            }

            case IpcCommands.GetAppEnergy:
            {
                var now = DateTimeOffset.UtcNow;
                AppEnergyQueryRequest? appReq = null;
                if (!string.IsNullOrWhiteSpace(request.PayloadJson))
                {
                    appReq = JsonSerializer.Deserialize<AppEnergyQueryRequest>(request.PayloadJson, NamedPipeIpcServer.JsonOptions);
                }

                var fromUtc = appReq?.FromUtc ?? now.AddHours(-1);
                var toUtc = appReq?.ToUtc ?? now;
                var limit = appReq is { Limit: > 0 } ? appReq.Limit : 20;

                var apps = await _database.GetTopAppsAsync(fromUtc, toUtc, limit, ct).ConfigureAwait(false);
                if (apps.Count == 0)
                {
                    var cachedApps = Volatile.Read(ref _latestTopApps);
                    if (cachedApps.Count > 0)
                    {
                        apps = cachedApps.Take(limit).ToList();
                    }
                }

                return OkJson(apps, corrId);
            }

            case IpcCommands.ReloadConfig:
            {
                var loadedSettings = await _database.LoadSettingsAsync(ct).ConfigureAwait(false);
                var loadedCal = await GetActiveCalibrationSafeAsync(ct).ConfigureAwait(false);
                var loadedTariff = await _database.GetActiveTariffAsync(ct).ConfigureAwait(false);

                await _pipelineLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var oldPolicy = _settings.SamplingPolicy;
                    _settings = loadedSettings;
                    if (_notifications is NotificationService notifSvc)
                    {
                        notifSvc.SetLanguage(loadedSettings.Language);
                    }
                    _activeCalibration = loadedCal;
                    if (loadedTariff is not null)
                    {
                        _activeTariff = loadedTariff;
                    }
                    if (oldPolicy != _settings.SamplingPolicy)
                    {
                        _energyIntegrator = new EnergyIntegrator(new EnergyIntegratorOptions
                        {
                            SamplingPolicy = _settings.SamplingPolicy
                        });
                    }
                    var status = BuildServiceStatusUnsafe();
                    Volatile.Write(ref _latestServiceStatus, status);
                }
                finally
                {
                    _pipelineLock.Release();
                }

                return new IpcResponse(true, null, "true", corrId);
            }

            case IpcCommands.TriggerTariffCheck:
            {
                var outcome = await RunTariffCheckSafeAsync(force: true, ct).ConfigureAwait(false);
                return OkJson(outcome, corrId);
            }

            case IpcCommands.SyncSmartMeterNow:
            {
                await _pipelineLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    _lastSmartMeterPollUtc = DateTimeOffset.MinValue;
                    _smartMeterOfflineSyncPending = true;
                    var sample = await PollSmartMeterIfDueUnsafeAsync(DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
                    return new IpcResponse(true, null, JsonSerializer.Serialize(sample is not null, NamedPipeIpcServer.JsonOptions), corrId);
                }
                finally
                {
                    _pipelineLock.Release();
                }
            }

            case IpcCommands.SetSamplingProfile:
            {
                if (!TryParseSamplingPolicy(request.PayloadJson, out var policy))
                {
                    return new IpcResponse(false, "Invalid SamplingPolicy payload.", null, corrId);
                }

                await _pipelineLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    _settings = _settings with { SamplingPolicy = policy };
                    await _database.SaveSettingsAsync(_settings, ct).ConfigureAwait(false);
                    _energyIntegrator = new EnergyIntegrator(new EnergyIntegratorOptions
                    {
                        SamplingPolicy = policy
                    });

                    var status = BuildServiceStatusUnsafe();
                    Volatile.Write(ref _latestServiceStatus, status);
                    var snap = Volatile.Read(ref _latestSnapshot);
                    if (snap is not null)
                    {
                        Volatile.Write(ref _latestSnapshot, snap with
                        {
                            SamplingPolicy = policy,
                            ServiceStatus = status
                        });
                    }
                }
                finally
                {
                    _pipelineLock.Release();
                }

                return new IpcResponse(true, null, "true", corrId);
            }

            case IpcCommands.SaveSmartMeterSecret:
            {
                if (string.IsNullOrWhiteSpace(request.PayloadJson))
                {
                    return new IpcResponse(false, "Missing SaveSmartMeterSecretRequest payload.", null, corrId);
                }

                var req = JsonSerializer.Deserialize<SaveSmartMeterSecretRequest>(request.PayloadJson, NamedPipeIpcServer.JsonOptions);
                if (req is null || string.IsNullOrWhiteSpace(req.SecretKey))
                {
                    return new IpcResponse(false, "SecretKey cannot be empty.", null, corrId);
                }

                _secretStore.SaveSecret(req.SecretKey, req.SecretValue ?? string.Empty);
                return new IpcResponse(true, null, "true", corrId);
            }

            case IpcCommands.ExportBackup:
            {
                string? destPath = null;
                if (!string.IsNullOrWhiteSpace(request.PayloadJson))
                {
                    var trimmed = request.PayloadJson.Trim();
                    if (trimmed.StartsWith('{'))
                    {
                        var req = JsonSerializer.Deserialize<ExportBackupRequest>(trimmed, NamedPipeIpcServer.JsonOptions);
                        destPath = req?.DestinationPath;
                    }
                    else
                    {
                        destPath = JsonSerializer.Deserialize<string>(trimmed, NamedPipeIpcServer.JsonOptions);
                    }
                }

                if (string.IsNullOrWhiteSpace(destPath))
                {
                    destPath = Path.Combine(_options.BackupsDirectory, $"wattscope-backup-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.db");
                }

                await _pipelineLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await FlushPendingBatchesUnsafeAsync(ct, forceDrainAppBuffer: true).ConfigureAwait(false);
                }
                finally
                {
                    _pipelineLock.Release();
                }

                await _database.BackupDatabaseAsync(destPath, ct).ConfigureAwait(false);
                return new IpcResponse(true, null, JsonSerializer.Serialize(destPath, NamedPipeIpcServer.JsonOptions), corrId);
            }

            case IpcCommands.GetServiceStatus:
            case "GetStatus":
            {
                var status = Volatile.Read(ref _latestServiceStatus);
                if (status is not null)
                {
                    var freshStatus = status with
                    {
                        UptimeSeconds = Math.Round(Math.Max(0.0, (DateTimeOffset.UtcNow - _startedUtc).TotalSeconds), 1),
                        IsMonitoringPaused = _isPaused
                    };
                    return OkJson(freshStatus, corrId);
                }

                return OkJson(BuildServiceStatusLockFree(), corrId);
            }

            case IpcCommands.PauseMonitoring:
            {
                await _pipelineLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_isPaused)
                    {
                        var currentStatus = Volatile.Read(ref _latestServiceStatus) ?? BuildServiceStatusUnsafe();
                        return OkJson(currentStatus, corrId);
                    }

                    _isPaused = true;
                    _pausedAtUtc = DateTimeOffset.UtcNow;
                    await FlushPendingBatchesUnsafeAsync(ct, forceDrainAppBuffer: true).ConfigureAwait(false);

                    _energyIntegrator = new EnergyIntegrator(new EnergyIntegratorOptions
                    {
                        SamplingPolicy = _settings.SamplingPolicy
                    });
                    _smartMeterOfflineSyncPending = false;
                    _lastSmartMeterCounterWh = null;
                    _lastSmartMeterCounterUtc = null;

                    var status = BuildServiceStatusUnsafe();
                    Volatile.Write(ref _latestServiceStatus, status);
                    var snap = Volatile.Read(ref _latestSnapshot);
                    if (snap is not null)
                    {
                        Volatile.Write(ref _latestSnapshot, snap with
                        {
                            IsMonitoringPaused = true,
                            ServiceStatus = status
                        });
                    }

                    Log.Information("Monitoring paused via IPC at {PausedAtUtc:O}.", _pausedAtUtc);
                    return OkJson(status, corrId);
                }
                finally
                {
                    _pipelineLock.Release();
                }
            }

            case IpcCommands.ResumeMonitoring:
            {
                await _pipelineLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!_isPaused)
                    {
                        var currentStatus = Volatile.Read(ref _latestServiceStatus) ?? BuildServiceStatusUnsafe();
                        return OkJson(currentStatus, corrId);
                    }

                    var resumeUtc = DateTimeOffset.UtcNow;
                    var startUtc = _pausedAtUtc ?? resumeUtc;
                    if (resumeUtc < startUtc)
                    {
                        resumeUtc = startUtc;
                    }

                    _isPaused = false;
                    _pausedAtUtc = null;
                    _energyIntegrator = new EnergyIntegrator(new EnergyIntegratorOptions
                    {
                        SamplingPolicy = _settings.SamplingPolicy
                    });
                    _smartMeterOfflineSyncPending = false;
                    _lastSmartMeterCounterWh = null;
                    _lastSmartMeterCounterUtc = null;

                    var gap = new EnergyGapRecord(
                        Guid.NewGuid().ToString("N"),
                        startUtc,
                        resumeUtc,
                        EnergyGapReason.MonitoringPaused,
                        UnmeasuredEstimateFlag: false,
                        "Monitoring paused by user via System Tray / IPC; power not extrapolated across pause interval.");
                    await _database.RecordGapAsync(gap, ct).ConfigureAwait(false);

                    var status = BuildServiceStatusUnsafe();
                    Volatile.Write(ref _latestServiceStatus, status);
                    var snap = Volatile.Read(ref _latestSnapshot);
                    if (snap is not null)
                    {
                        Volatile.Write(ref _latestSnapshot, snap with
                        {
                            IsMonitoringPaused = false,
                            ServiceStatus = status
                        });
                    }

                    Log.Information("Monitoring resumed via IPC: recorded MonitoringPaused gap {Start:O} -> {End:O}.", startUtc, resumeUtc);
                    return OkJson(status, corrId);
                }
                finally
                {
                    _pipelineLock.Release();
                }
            }

            case IpcCommands.ShutdownService:
            {
                await _pipelineLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await ExecuteCleanShutdownFlushUnsafeAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _pipelineLock.Release();
                }

                Log.Information("ShutdownService IPC received: WAL checkpointed and clean shutdown marker written; stopping host.");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(75).ConfigureAwait(false);
                    try
                    {
                        ShutdownRequested?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "ShutdownRequested handler threw.");
                    }
                    _hostLifetime?.StopApplication();
                });

                return new IpcResponse(true, null, "true", corrId);
            }

            case IpcCommands.TriggerIntegrityCheck:
            {
                var report = await _database.RunIntegrityCheckAsync(ct).ConfigureAwait(false);
                return OkJson(report, corrId);
            }

            case "GetBillingSummary":
            {
                var cycleReport = await _analyticsQuery.GetBillingCycleReportAsync(_settings, cancellationToken: ct).ConfigureAwait(false);
                return OkJson(cycleReport.Billing, corrId);
            }

            default:
                return new IpcResponse(false, $"Unknown IPC command '{cmd}'.", null, corrId);
        }
    }

    private static IpcResponse OkJson<T>(T value, string correlationId) =>
        new(true, null, JsonSerializer.Serialize(value, NamedPipeIpcServer.JsonOptions), correlationId);

    private static bool TryParseSamplingPolicy(string? payloadJson, out SamplingPolicy policy)
    {
        policy = SamplingPolicy.Sec1;
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var el = doc.RootElement;
            if (el.ValueKind == JsonValueKind.Object)
            {
                if (el.TryGetProperty("samplingPolicy", out var sp)) el = sp;
                else if (el.TryGetProperty("SamplingPolicy", out var sp2)) el = sp2;
                else if (el.TryGetProperty("policy", out var p)) el = p;
            }

            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num) && Enum.IsDefined(typeof(SamplingPolicy), num))
            {
                policy = (SamplingPolicy)num;
                return true;
            }

            if (el.ValueKind == JsonValueKind.String && Enum.TryParse<SamplingPolicy>(el.GetString(), ignoreCase: true, out var parsed))
            {
                policy = parsed;
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private async Task ExecuteCleanShutdownFlushUnsafeAsync(CancellationToken ct)
    {
        if (_shutdownFlushed)
        {
            return;
        }
        _shutdownFlushed = true;

        if (_isPaused && _pausedAtUtc.HasValue)
        {
            var endUtc = DateTimeOffset.UtcNow;
            var startUtc = _pausedAtUtc.Value;
            if (endUtc < startUtc)
            {
                endUtc = startUtc;
            }

            _isPaused = false;
            _pausedAtUtc = null;
            _energyIntegrator = new EnergyIntegrator(new EnergyIntegratorOptions
            {
                SamplingPolicy = _settings.SamplingPolicy
            });
            _smartMeterOfflineSyncPending = false;
            _lastSmartMeterCounterWh = null;
            _lastSmartMeterCounterUtc = null;

            var gap = new EnergyGapRecord(
                Guid.NewGuid().ToString("N"),
                startUtc,
                endUtc,
                EnergyGapReason.MonitoringPaused,
                UnmeasuredEstimateFlag: false,
                "Monitoring paused by user via System Tray / IPC; closed cleanly on service shutdown without power extrapolation.");
            await _database.RecordGapAsync(gap, ct).ConfigureAwait(false);
        }

        await FlushPendingBatchesUnsafeAsync(ct, forceDrainAppBuffer: true).ConfigureAwait(false);
        if (_database is SqliteTelemetryDatabase sqliteDb)
        {
            try
            {
                await sqliteDb.MaterializeIncrementalRollupsAsync(DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Incremental rollup materialization on clean shutdown failed.");
            }
        }
        _energyIntegrator.OnPowerTransition(PowerTransitionKind.CleanShutdown, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
        SaveRuntimeStateUnsafe();
        await _database.CheckpointWalAsync(ct).ConfigureAwait(false);
        WriteCleanShutdownMarker();
    }

    private DateOnly GetVietnamTodayDate(DateTimeOffset utcNow) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, _vietnamTz).DateTime);

    private void OnPowerModeChanged(PowerTransitionKind mode)
    {
        if (mode == PowerTransitionKind.Suspend)
        {
            _isSuspended = true;
            _ = Task.Run(async () =>
            {
                await _pipelineLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    await FlushPendingBatchesUnsafeAsync(CancellationToken.None, forceDrainAppBuffer: true).ConfigureAwait(false);
                    _energyIntegrator.OnPowerTransition(PowerTransitionKind.Suspend, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
                    Log.Information("System Suspend received: flushed DB batch and marked EnergyIntegrator suspended.");
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Error handling Suspend transition.");
                }
                finally
                {
                    _pipelineLock.Release();
                }
            });
        }
        else if (mode == PowerTransitionKind.Resume)
        {
            _isSuspended = false;
            TriggerTopologyRefreshOffLock("PowerResume");
            _ = Task.Run(async () =>
            {
                await _pipelineLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    var gap = _energyIntegrator.OnPowerTransition(PowerTransitionKind.Resume, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
                    if (gap is not null)
                    {
                        await _database.RecordGapAsync(gap, CancellationToken.None).ConfigureAwait(false);
                        Log.Information("System Resume received: recorded SleepOrHibernate gap {Start} -> {End}", gap.StartUtc, gap.EndUtc);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Error handling Resume transition.");
                }
                finally
                {
                    _pipelineLock.Release();
                }
            });
        }
        else if (mode == PowerTransitionKind.CleanShutdown)
        {
            _ = Task.Run(async () =>
            {
                await _pipelineLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    await ExecuteCleanShutdownFlushUnsafeAsync(CancellationToken.None).ConfigureAwait(false);
                    Log.Information("System CleanShutdown (WM_ENDSESSION) handled: flushed DB, checkpointed WAL, wrote clean shutdown marker.");
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Error handling CleanShutdown transition.");
                }
                finally
                {
                    _pipelineLock.Release();
                }

                try
                {
                    ShutdownRequested?.Invoke();
                }
                catch
                {
                }
                _hostLifetime?.StopApplication();
            });
        }
    }

    private void OnDeviceTopologyChanged()
    {
        Log.Information("WM_DEVICECHANGE topology refresh queued off-lock.");
        TriggerTopologyRefreshOffLock("WM_DEVICECHANGE");
    }

    private LiveSnapshotDto BuildSnapshotUnsafe(PowerBreakdown breakdown, EnergyDeltaResult delta, ServiceStatusDto status)
    {
        bool vi = WattScopeFormatter.IsVietnamese(_settings.Language);
        var warnings = new List<string>();
        if (!string.IsNullOrWhiteSpace(_integrityWarning))
        {
            warnings.Add(vi
                ? $"Cảnh báo toàn vẹn cơ sở dữ liệu: {_integrityWarning}"
                : $"Database integrity notice: {_integrityWarning}");
        }
        if (!_activeTariff.VerifiedFromOfficialWeb)
        {
            warnings.Add(vi
                ? "Biểu giá đang dùng bản tham chiếu nội bộ (chờ xác minh trực tuyến từ EVN)."
                : "Tariff schedule using embedded reference seed (live EVN web verification pending).");
        }
        if (!_settings.PowerModel.Psu.IsUserConfigured && _activeCalibration is null or { SampleCount: 0 })
        {
            warnings.Add(vi
                ? "Đang dùng đường cong PSU mặc định generic 450W chưa chứng nhận (hiệu suất ~72%) cho đến khi hiệu chỉnh."
                : "PSU curve uses generic 450W uncertified default (~72% efficiency) until calibrated.");
        }

        double pcAcWatts = double.IsFinite(breakdown.PPcAcWatts) && breakdown.PPcAcWatts > 0.0
            ? breakdown.PPcAcWatts
            : 0.0;
        double systemBackgroundWatts = 0.0;
        double unallocatedWatts = pcAcWatts;
        var appResult = _latestAppResult;
        if (appResult is not null && pcAcWatts > 0.0)
        {
            double userAppsSum = 0.0;
            foreach (var app in appResult.Apps)
            {
                if (double.IsFinite(app.AttributedWatts) && app.AttributedWatts > 0.0)
                {
                    userAppsSum += app.AttributedWatts;
                }
            }

            double rawSysBg = double.IsFinite(appResult.SystemBackgroundWatts) && appResult.SystemBackgroundWatts > 0.0
                ? appResult.SystemBackgroundWatts
                : 0.0;

            if (userAppsSum + rawSysBg > pcAcWatts && (userAppsSum + rawSysBg) > 0.0)
            {
                double scale = pcAcWatts / (userAppsSum + rawSysBg);
                systemBackgroundWatts = rawSysBg * scale;
                unallocatedWatts = Math.Max(0.0, pcAcWatts - (userAppsSum * scale) - systemBackgroundWatts);
            }
            else
            {
                systemBackgroundWatts = rawSysBg;
                unallocatedWatts = Math.Max(0.0, pcAcWatts - userAppsSum - systemBackgroundWatts);
            }
        }

        return new LiveSnapshotDto
        {
            Breakdown = breakdown,
            LastEnergyDelta = delta,
            TodayEnergyKwh = Math.Round(_todayEnergyKwh, 6),
            TodayCostVnd = Math.Round(_todayCostVnd, 0, MidpointRounding.AwayFromZero),
            MonthEnergyKwh = Math.Round(_monthEnergyKwh, 6),
            MonthCostVnd = Math.Round(_monthCostVnd, 0, MidpointRounding.AwayFromZero),
            ActivePowerState = _activePowerState,
            TopApps = Volatile.Read(ref _latestTopApps),
            ActiveTariff = _activeTariff,
            SamplingPolicy = _settings.SamplingPolicy,
            IsElevated = _options.IsElevated,
            CollectorMode = GetCollectorModeLabel(),
            ServiceVersion = typeof(MonitoringHostedService).Assembly.GetName().Version?.ToString(3) ?? "2.0.0",
            Capabilities = Volatile.Read(ref _latestCapabilities),
            Warnings = warnings,
            ServiceStatus = status,
            IsMonitoringPaused = _isPaused,
            TodayAvgWatts = Math.Round(_todayAvgWatts, 2),
            TodayPeakWatts = Math.Round(_todayPeakWatts, 2),
            SystemBackgroundWatts = Math.Round(systemBackgroundWatts, 2),
            UnallocatedWatts = Math.Round(unallocatedWatts, 2),
            ValidTelemetryHours = Math.Round(_validTelemetryHours, 3),
            ValidTelemetryDays = _validTelemetryDays,
            FirstTelemetryDateInCycle = _firstTelemetryDateInCycle
        };
    }

    private ServiceStatusDto BuildServiceStatusUnsafe()
    {
        var now = DateTimeOffset.UtcNow;
        if (_lastDbSizeCheckUtc == DateTimeOffset.MinValue || (now - _lastDbSizeCheckUtc) >= DbSizeCacheInterval)
        {
            long size = File.Exists(_options.DatabasePath) ? new FileInfo(_options.DatabasePath).Length : 0;
            Interlocked.Exchange(ref _cachedDbSizeBytes, size);
            _lastDbSizeCheckUtc = now;
        }

        int intervalMs = (int)SamplingPolicyHelper.GetInterval(_settings.SamplingPolicy).TotalMilliseconds;
        Volatile.Write(ref _activeSampleIntervalMs, intervalMs);
        return new ServiceStatusDto(
            GetCollectorModeLabel(),
            _options.IsElevated,
            _options.DatabasePath,
            Math.Round(Math.Max(0.0, (now - _startedUtc).TotalSeconds), 1),
            intervalMs,
            _lastSampleUtc,
            Interlocked.Read(ref _cachedDbSizeBytes),
            _cachedProviderNames,
            _isPaused);
    }

    private ServiceStatusDto BuildServiceStatusLockFree()
    {
        var now = DateTimeOffset.UtcNow;
        return new ServiceStatusDto(
            GetCollectorModeLabel(),
            _options.IsElevated,
            _options.DatabasePath,
            Math.Round(Math.Max(0.0, (now - _startedUtc).TotalSeconds), 1),
            Volatile.Read(ref _activeSampleIntervalMs),
            null,
            Interlocked.Read(ref _cachedDbSizeBytes),
            _cachedProviderNames,
            _isPaused);
    }

    private decimal ComputeIncrementalSampleCostVnd(double deltaKwh)
    {
        if (deltaKwh <= 0.0 || !double.IsFinite(deltaKwh))
        {
            return 0m;
        }

        var vatFactor = _settings.IncludeVat ? (1m + _activeTariff.VatRate) : 1m;
        decimal unitRate;

        switch (_settings.BillingMode)
        {
            case BillingCalculationMode.FixedRate:
                unitRate = _settings.FixedRateVnd;
                break;

            case BillingCalculationMode.AverageReference:
                unitRate = _activeTariff.AverageReferenceRateVnd
                    ?? (_activeTariff.Tiers.Count > 0 ? _activeTariff.Tiers.Average(t => t.UnitPriceExVatVnd) : 2159.9037m);
                break;

            case BillingCalculationMode.HouseholdIncremental:
            case BillingCalculationMode.EvnProgressive:
            default:
                decimal cumulativeKwh = (_settings.BillingMode == BillingCalculationMode.HouseholdIncremental
                    ? _settings.BaseHouseholdMonthlyKwh
                    : 0m) + (decimal)Math.Max(0.0, _monthEnergyKwh);
                var tier = _activeTariff.Tiers
                    .OrderBy(t => t.FromKwhInclusive)
                    .FirstOrDefault(t => cumulativeKwh >= t.FromKwhInclusive && (t.ToKwhExclusive is null || cumulativeKwh < t.ToKwhExclusive))
                    ?? _activeTariff.Tiers.LastOrDefault();
                unitRate = tier?.UnitPriceExVatVnd ?? 1901m;
                break;
        }

        return (decimal)deltaKwh * unitRate * vatFactor;
    }

    private async Task<CalibrationProfile?> GetActiveCalibrationSafeAsync(CancellationToken ct)
    {
        if (_database is SqliteTelemetryDatabase sqliteDb)
        {
            var dbProfile = await sqliteDb.GetActiveCalibrationProfileAsync(ct).ConfigureAwait(false);
            if (dbProfile is not null)
            {
                return dbProfile;
            }
        }

        var svcProfile = _calibrationService.GetActiveProfile();
        return svcProfile.SampleCount > 0 ? svcProfile : null;
    }

    private string GetCollectorModeLabel()
    {
        if (_options.IsServiceMode) return "WindowsService";
        if (_options.IsPortable) return "Portable";
        return "UserMode";
    }

    private bool ConsumeCleanShutdownMarker()
    {
        try
        {
            if (File.Exists(_options.CleanShutdownMarkerPath))
            {
                File.Delete(_options.CleanShutdownMarkerPath);
                return true;
            }
        }
        catch
        {
        }
        return false;
    }

    private void WriteCleanShutdownMarker()
    {
        try
        {
            Directory.CreateDirectory(_options.DataDirectory);
            File.WriteAllText(_options.CleanShutdownMarkerPath, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        }
        catch
        {
        }
    }

    private void LoadRuntimeState()
    {
        try
        {
            if (!File.Exists(_options.RuntimeStatePath))
            {
                return;
            }

            var json = File.ReadAllText(_options.RuntimeStatePath);
            var state = JsonSerializer.Deserialize<RuntimeStateSnapshot>(json, NamedPipeIpcServer.JsonOptions);
            if (state is not null)
            {
                _lastSmartMeterCounterWh = state.LastSmartMeterCounterWh;
                _lastSmartMeterCounterUtc = state.LastSmartMeterCounterUtc;
            }
        }
        catch
        {
        }
    }

    private void SaveRuntimeStateUnsafe()
    {
        try
        {
            Directory.CreateDirectory(_options.DataDirectory);
            var state = new RuntimeStateSnapshot(_lastSmartMeterCounterWh, _lastSmartMeterCounterUtc);
            File.WriteAllText(_options.RuntimeStatePath, JsonSerializer.Serialize(state, NamedPipeIpcServer.JsonOptions));
        }
        catch
        {
        }
    }

    private sealed record RuntimeStateSnapshot(double? LastSmartMeterCounterWh, DateTimeOffset? LastSmartMeterCounterUtc);
}
