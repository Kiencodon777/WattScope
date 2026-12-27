using System.IO;
using System.Windows;
using Serilog;
using WattScope.Analytics;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Formatting;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.Core.Runtime;
using WattScope.Database;
using WattScope.Notifications;

namespace WattScope.UI.Services;

public sealed class AppStateStore : IDisposable
{
    private const int LiveBufferCapacity = 300;
    private const int TrayWatchdogIntervalMs = 15_000;
    private static readonly TimeSpan PeriodicMemoryTrimInterval = TimeSpan.FromMinutes(5);
    private DateTimeOffset _lastMemoryTrimUtc = DateTimeOffset.UtcNow;

    private readonly IpcPipeClient _ipc;
    private readonly SqliteTelemetryDatabase _database;
    private readonly AnalyticsQueryService _analytics;
    private readonly NotificationService _notifications;
    private readonly InAppToastSink _toastSink;
    private readonly ThemeService _themeService;
    private readonly LocalizationService _localizationService;
    private readonly FullscreenGameDetector _gameDetector;
    private readonly BackgroundHostLauncher _hostLauncher;
    private readonly ITariffUpdater? _tariffUpdater;

    private readonly List<RollupBucket> _liveHistory = new(LiveBufferCapacity);
    private readonly object _lock = new();
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;
    private volatile bool _isUiActive = true;
    private volatile bool _isServiceStopped;

    public AppSettings Settings { get; private set; } = new();
    public LiveSnapshotDto? CurrentSnapshot { get; private set; }
    public ServiceStatusDto? ServiceStatus { get; private set; }
    public BillingResult? CurrentBilling { get; private set; }
    public TariffSchedule ActiveTariff { get; private set; } = EvnReferenceSeeds.CreateDecision2892ReferenceSeed();
    public bool IsConnected { get; private set; }
    public bool IsMonitoringPaused { get; private set; }
    public bool IsServiceStopped => _isServiceStopped;
    public bool IsUiActive => _isUiActive;
    public bool IsFullscreenGameActive { get; private set; }
    public bool WasMigratedFromV1 { get; private set; }
    public double IpcLatencyMs => _ipc.LastRoundtripMs;
    public string ConnectionLabel => IsConnected ? (CurrentSnapshot?.CollectorMode ?? "Connected") : "Offline";
    public string TrayTooltipText { get; private set; } = "WattScope – Giám sát điện năng PC";

    public event EventHandler? SnapshotUpdated;
    public event EventHandler? SettingsUpdated;
    public event EventHandler? TrayStatusUpdated;
    public event EventHandler<AlertNotification>? ToastReceived;

    public AppStateStore(
        IpcPipeClient ipc,
        SqliteTelemetryDatabase database,
        AnalyticsQueryService analytics,
        NotificationService notifications,
        InAppToastSink toastSink,
        ThemeService themeService,
        LocalizationService localizationService,
        FullscreenGameDetector gameDetector,
        BackgroundHostLauncher hostLauncher,
        ITariffUpdater? tariffUpdater = null)
    {
        _ipc = ipc;
        _database = database;
        _analytics = analytics;
        _notifications = notifications;
        _toastSink = toastSink;
        _themeService = themeService;
        _localizationService = localizationService;
        _gameDetector = gameDetector;
        _hostLauncher = hostLauncher;
        _tariffUpdater = tariffUpdater;

        _toastSink.ToastRequested += (_, alert) =>
        {
            RaiseOnDispatcher(() => ToastReceived?.Invoke(this, alert));
        };
    }

    private static void RaiseOnDispatcher(Action action)
    {
        if (Application.Current is { } app)
        {
            _ = app.Dispatcher.BeginInvoke(action);
        }
        else
        {
            action();
        }
    }

    public async Task InitializeAsync(bool startUiActive = true, CancellationToken ct = default)
    {
        _isUiActive = startUiActive;
        try
        {
            await _database.EnsureReadyForUiAsync(ct).ConfigureAwait(false);
            Settings = await _database.LoadSettingsAsync(ct).ConfigureAwait(false);
            ActiveTariff = await _database.GetActiveTariffAsync(ct).ConfigureAwait(false)
                ?? EvnReferenceSeeds.CreateDecision2892ReferenceSeed();

            var lastSampleUtc = await _database.GetLastSampleTimestampAsync(ct).ConfigureAwait(false);
            if (lastSampleUtc is not null && !Settings.FirstRunCompleted)
            {
                // Existing V1 history detected: preserve everything silently and mark first-run complete.
                WasMigratedFromV1 = true;
                Settings = Settings with { FirstRunCompleted = true };
                await _database.SaveSettingsAsync(Settings, ct).ConfigureAwait(false);
            }
            else if (lastSampleUtc is not null && Settings.FirstRunCompleted)
            {
                // DB migrated by SchemaMigrations v1->v2; check if migration happened cleanly.
                WasMigratedFromV1 = false;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Initial DB load in UI encountered an issue; proceeding with defaults.");
        }

        void ApplyUiPreferences()
        {
            _localizationService.SetLanguage(Settings.Language);
            _themeService.Initialize(Settings.Theme, Settings.ReduceMotion);
        }

        if (Application.Current is { } app)
        {
            await app.Dispatcher.InvokeAsync(ApplyUiPreferences);
        }
        else
        {
            ApplyUiPreferences();
        }

        await _hostLauncher.EnsureCollectorRunningAsync(ct).ConfigureAwait(false);
        await PollOnceAsync(ct).ConfigureAwait(false);

        _pollCts = new CancellationTokenSource();
        _pollTask = Task.Run(() => PollLoopAsync(_pollCts.Token));
    }

    public void SetUiActive(bool isActive)
    {
        if (_isUiActive == isActive)
        {
            return;
        }

        _isUiActive = isActive;
        if (isActive && !_isServiceStopped)
        {
            _ = Task.Run(() => PollOnceAsync(CancellationToken.None));
        }
    }

    public IReadOnlyList<RollupBucket> GetLiveHistoryCopy()
    {
        lock (_lock)
        {
            return _liveHistory.ToList();
        }
    }

    public void ClearLiveVisualCache()
    {
        // Keep a minimal tail or allow charts to reload cleanly when UI reopens.
        lock (_lock)
        {
            if (_liveHistory.Count > 60)
            {
                _liveHistory.RemoveRange(0, _liveHistory.Count - 60);
            }
        }
    }

    public async Task SaveAndReloadSettingsAsync(AppSettings updated, CancellationToken ct = default)
    {
        Settings = updated;
        await _database.SaveSettingsAsync(updated, ct).ConfigureAwait(false);
        try
        {
            _ = await _ipc.ReloadConfigAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "ReloadConfigAsync skipped while collector offline.");
        }

        void ApplyUpdatedSettings()
        {
            _themeService.SetThemePreference(updated.Theme);
            _themeService.SetReduceMotion(updated.ReduceMotion);
            if (!string.Equals(_localizationService.CurrentLanguage, updated.Language, StringComparison.OrdinalIgnoreCase))
            {
                _localizationService.SetLanguage(updated.Language);
            }
            SettingsUpdated?.Invoke(this, EventArgs.Empty);
        }

        if (Application.Current is { } app)
        {
            await app.Dispatcher.InvokeAsync(ApplyUpdatedSettings);
        }
        else
        {
            ApplyUpdatedSettings();
        }
    }

    public async Task SetSamplingPolicyAsync(SamplingPolicy policy, CancellationToken ct = default)
    {
        Settings = Settings with { SamplingPolicy = policy };
        await _database.SaveSettingsAsync(Settings, ct).ConfigureAwait(false);
        try
        {
            await _ipc.SetSamplingProfileAsync(policy, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "SetSamplingProfileAsync skipped while collector offline.");
        }

        if (Application.Current is { } app)
        {
            await app.Dispatcher.InvokeAsync(() => SettingsUpdated?.Invoke(this, EventArgs.Empty));
        }
        else
        {
            SettingsUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task<bool> PauseMonitoringAsync(CancellationToken ct = default)
    {
        bool ok = false;
        try
        {
            ok = await _ipc.PauseMonitoringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "PauseMonitoringAsync failed.");
        }

        if (ok)
        {
            IsMonitoringPaused = true;
            if (CurrentSnapshot is not null)
            {
                CurrentSnapshot = CurrentSnapshot with
                {
                    IsMonitoringPaused = true,
                    ServiceStatus = CurrentSnapshot.ServiceStatus is not null
                        ? CurrentSnapshot.ServiceStatus with { IsMonitoringPaused = true }
                        : null
                };
            }
            if (ServiceStatus is not null)
            {
                ServiceStatus = ServiceStatus with { IsMonitoringPaused = true };
            }
            UpdateTrayTooltip();
            RaiseOnDispatcher(() =>
            {
                SnapshotUpdated?.Invoke(this, EventArgs.Empty);
                TrayStatusUpdated?.Invoke(this, EventArgs.Empty);
            });
        }

        return ok;
    }

    public async Task<bool> ResumeMonitoringAsync(CancellationToken ct = default)
    {
        bool ok = false;
        try
        {
            ok = await _ipc.ResumeMonitoringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "ResumeMonitoringAsync failed.");
        }

        if (ok)
        {
            _isServiceStopped = false;
            IsMonitoringPaused = false;
            if (CurrentSnapshot is not null)
            {
                CurrentSnapshot = CurrentSnapshot with
                {
                    IsMonitoringPaused = false,
                    ServiceStatus = CurrentSnapshot.ServiceStatus is not null
                        ? CurrentSnapshot.ServiceStatus with { IsMonitoringPaused = false }
                        : null
                };
            }
            if (ServiceStatus is not null)
            {
                ServiceStatus = ServiceStatus with { IsMonitoringPaused = false };
            }
            UpdateTrayTooltip();
            RaiseOnDispatcher(() =>
            {
                SnapshotUpdated?.Invoke(this, EventArgs.Empty);
                TrayStatusUpdated?.Invoke(this, EventArgs.Empty);
            });
        }

        return ok;
    }

    public void UpdateActiveTariff(TariffSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ActiveTariff = schedule;
        if (CurrentSnapshot is not null)
        {
            CurrentSnapshot = CurrentSnapshot with { ActiveTariff = schedule };
        }
        RaiseOnDispatcher(() => SnapshotUpdated?.Invoke(this, EventArgs.Empty));
    }

    public async Task<TariffUpdateOutcome> CheckTariffFromTrayAsync(CancellationToken ct = default)
    {
        TariffUpdateOutcome? outcome = null;
        try
        {
            outcome = await _ipc.TriggerTariffCheckAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "IPC TriggerTariffCheckAsync failed; falling back to local tariff updater.");
        }

        if (outcome is null && _tariffUpdater is not null)
        {
            try
            {
                outcome = await _tariffUpdater.CheckForUpdatesAsync(force: true, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Local tariff updater CheckForUpdatesAsync failed.");
                outcome = new TariffUpdateOutcome(
                    TariffUpdateStatus.Failed,
                    ActiveTariff,
                    ActiveTariff.SourceUrl,
                    ex.Message,
                    DateTimeOffset.UtcNow);
            }
        }

        outcome ??= new TariffUpdateOutcome(
            TariffUpdateStatus.OfflineCachedFallback,
            ActiveTariff,
            ActiveTariff.SourceUrl,
            "Background service unavailable; using cached tariff.",
            DateTimeOffset.UtcNow);

        if (outcome.Schedule is not null && outcome.Status == TariffUpdateStatus.Updated)
        {
            try
            {
                await _database.SaveTariffAsync(outcome.Schedule, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to persist updated tariff from tray check.");
            }

            UpdateActiveTariff(outcome.Schedule);
        }

        try
        {
            await _notifications.NotifyTariffCheckResultAsync(outcome, Settings.Alerts, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to dispatch tariff check notification.");
        }

        return outcome;
    }

    public async Task<bool> StopMonitoringServiceAsync(CancellationToken ct = default)
    {
        _isServiceStopped = true;
        try
        {
            _pollCts?.Cancel();
        }
        catch
        {
        }

        if (_pollTask is not null)
        {
            try
            {
                await _pollTask.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
            catch (TimeoutException)
            {
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "PollLoopAsync ended with exception during service shutdown.");
            }
        }

        try
        {
            bool stopped = await _ipc.ShutdownServiceAsync(ct).ConfigureAwait(false);
            IsConnected = false;
            IsMonitoringPaused = false;
            UpdateTrayTooltip();
            RaiseOnDispatcher(() =>
            {
                SnapshotUpdated?.Invoke(this, EventArgs.Empty);
                TrayStatusUpdated?.Invoke(this, EventArgs.Empty);
            });
            return stopped;
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or TimeoutException)
        {
            IsConnected = false;
            IsMonitoringPaused = false;
            UpdateTrayTooltip();
            RaiseOnDispatcher(() =>
            {
                SnapshotUpdated?.Invoke(this, EventArgs.Empty);
                TrayStatusUpdated?.Invoke(this, EventArgs.Empty);
            });
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "StopMonitoringServiceAsync failed.");
            return false;
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        int cycle = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_isUiActive)
                {
                    // UI windows closed/hidden: stop 1s UI polling & chart rendering, run 15s tray watchdog only.
                    if (!_isServiceStopped && !IsMonitoringPaused)
                    {
                        await RunTrayWatchdogTickAsync(ct).ConfigureAwait(false);
                    }
                    if ((DateTimeOffset.UtcNow - _lastMemoryTrimUtc) >= PeriodicMemoryTrimInterval)
                    {
                        _lastMemoryTrimUtc = DateTimeOffset.UtcNow;
                        MemoryTrimmer.TrimWorkingSet(compactGc: true);
                    }
                    await Task.Delay(TrayWatchdogIntervalMs, ct).ConfigureAwait(false);
                    continue;
                }

                await PollOnceAsync(ct).ConfigureAwait(false);
                cycle++;

                if ((DateTimeOffset.UtcNow - _lastMemoryTrimUtc) >= PeriodicMemoryTrimInterval)
                {
                    _lastMemoryTrimUtc = DateTimeOffset.UtcNow;
                    MemoryTrimmer.TrimWorkingSet(compactGc: false);
                }

                if (cycle % 5 == 0)
                {
                    bool gameActive = _gameDetector.IsFullscreenAppActive();
                    IsFullscreenGameActive = gameActive;
                    bool reduce = Settings.ReduceMotionInFullscreenGame && gameActive;
                    RaiseOnDispatcher(() => _themeService.SetFullscreenReduced(reduce));
                }

                if (cycle % 15 == 0)
                {
                    await RefreshBillingSummarySafeAsync(ct).ConfigureAwait(false);
                    UpdateTrayTooltip();
                    RaiseOnDispatcher(() => TrayStatusUpdated?.Invoke(this, EventArgs.Empty));
                }

                var delayMs = Settings.SamplingPolicy switch
                {
                    SamplingPolicy.Ms500 => 500,
                    SamplingPolicy.Sec1 => 1000,
                    SamplingPolicy.Sec2 => 2000,
                    SamplingPolicy.Sec5 => 5000,
                    SamplingPolicy.LowPower => 5000,
                    _ => 1000
                };
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "UI poll cycle exception.");
                await Task.Delay(1500, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task RunTrayWatchdogTickAsync(CancellationToken ct)
    {
        bool reachable = await BackgroundHostLauncher.IsPipeReachableAsync(350, ct).ConfigureAwait(false);
        if (!reachable && !_isServiceStopped && !IsMonitoringPaused)
        {
            Log.Information("Tray watchdog detected unreachable collector pipe; ensuring collector is running.");
            await _hostLauncher.EnsureCollectorRunningAsync(ct).ConfigureAwait(false);
        }

        try
        {
            var snap = await _ipc.GetLiveSnapshotAsync(ct).ConfigureAwait(false);
            if (snap is not null)
            {
                IsConnected = true;
                IsMonitoringPaused = snap.IsMonitoringPaused || (snap.ServiceStatus?.IsMonitoringPaused ?? false);
                CurrentSnapshot = snap;
            }
            else
            {
                IsConnected = false;
            }
        }
        catch
        {
            IsConnected = false;
        }

        UpdateTrayTooltip();
        RaiseOnDispatcher(() => TrayStatusUpdated?.Invoke(this, EventArgs.Empty));
    }

    public async Task PollOnceAsync(CancellationToken ct = default)
    {
        LiveSnapshotDto? snapshot = null;
        try
        {
            snapshot = await _ipc.GetLiveSnapshotAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            snapshot = null;
        }

        if (snapshot is not null)
        {
            IsConnected = true;
            IsMonitoringPaused = snapshot.IsMonitoringPaused || (snapshot.ServiceStatus?.IsMonitoringPaused ?? false);
            CurrentSnapshot = snapshot;
            if (snapshot.ActiveTariff is not null)
            {
                ActiveTariff = snapshot.ActiveTariff;
            }

            var b = snapshot.Breakdown;
            var bucket = new RollupBucket(
                b.TimestampUtc == default ? DateTimeOffset.UtcNow : b.TimestampUtc,
                b.PTotalWatts,
                b.PDcWatts,
                b.PTotalWatts,
                (snapshot.LastEnergyDelta?.DeltaKwh ?? 0.0) * 1000.0,
                0m,
                ActiveTariff.VersionId,
                1);

            lock (_lock)
            {
                if (_liveHistory.Count == 0 || _liveHistory[^1].BucketStartUtc != bucket.BucketStartUtc)
                {
                    _liveHistory.Add(bucket);
                    if (_liveHistory.Count > LiveBufferCapacity)
                    {
                        _liveHistory.RemoveAt(0);
                    }
                }
            }

            if (snapshot.ServiceStatus is not null)
            {
                ServiceStatus = snapshot.ServiceStatus;
            }
            else if (ServiceStatus is null)
            {
                try
                {
                    ServiceStatus = await _ipc.GetServiceStatusAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (CurrentBilling is null)
            {
                await RefreshBillingSummarySafeAsync(ct).ConfigureAwait(false);
            }

            try
            {
                await _notifications.EvaluateAlertsAsync(
                    snapshot.Breakdown,
                    CurrentBilling,
                    snapshot.Capabilities,
                    Settings.Alerts,
                    ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        else
        {
            IsConnected = false;
        }

        UpdateTrayTooltip();
        RaiseOnDispatcher(() => SnapshotUpdated?.Invoke(this, EventArgs.Empty));
    }

    private void UpdateTrayTooltip()
    {
        var lang = _localizationService.CurrentLanguage;
        var vi = _localizationService.IsVietnamese;

        if (_isServiceStopped)
        {
            TrayTooltipText = vi ? "WattScope – Đã dừng giám sát" : "WattScope – Monitoring stopped";
            return;
        }

        if (CurrentSnapshot is null || !IsConnected)
        {
            TrayTooltipText = IsMonitoringPaused
                ? (vi ? "WattScope – Tạm dừng" : "WattScope – Paused")
                : (vi ? "WattScope – Đang chờ dịch vụ nền" : "WattScope – Waiting for collector");
            return;
        }

        var s = CurrentSnapshot;
        var state = IsMonitoringPaused
            ? (vi ? " (Tạm dừng)" : " (Paused)")
            : string.Empty;
        var watts = WattScopeFormatter.FormatWatts(s.Breakdown.PTotalWatts, lang);
        var kwh = WattScopeFormatter.FormatKwh(s.TodayEnergyKwh, lang);
        var cost = WattScopeFormatter.FormatVnd(s.TodayCostVnd, lang);
        TrayTooltipText = $"WattScope{state}: {watts} | {kwh} ({cost})";
    }

    private async Task RefreshBillingSummarySafeAsync(CancellationToken ct)
    {
        try
        {
            var ipcBilling = await _ipc.GetBillingSummaryAsync(ct).ConfigureAwait(false);
            if (ipcBilling is not null)
            {
                CurrentBilling = ipcBilling;
                return;
            }
        }
        catch
        {
        }

        try
        {
            var report = await _analytics.GetBillingCycleReportAsync(Settings, cancellationToken: ct).ConfigureAwait(false);
            CurrentBilling = report.Billing;
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        _pollCts?.Cancel();
        _pollCts?.Dispose();
    }
}
