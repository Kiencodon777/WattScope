using System.IO;
using System.Windows;
using Serilog;
using WattScope.Analytics;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;
using WattScope.Database;
using WattScope.Notifications;

namespace WattScope.UI.Services;

public sealed class AppStateStore : IDisposable
{
    private const int LiveBufferCapacity = 300;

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

    public AppSettings Settings { get; private set; } = new();
    public LiveSnapshotDto? CurrentSnapshot { get; private set; }
    public ServiceStatusDto? ServiceStatus { get; private set; }
    public BillingResult? CurrentBilling { get; private set; }
    public TariffSchedule ActiveTariff { get; private set; } = EvnReferenceSeeds.CreateDecision2892ReferenceSeed();
    public bool IsConnected { get; private set; }
    public bool IsMonitoringPaused { get; private set; }
    public bool IsFullscreenGameActive { get; private set; }
    public double IpcLatencyMs => _ipc.LastRoundtripMs;
    public string ConnectionLabel => IsConnected ? (CurrentSnapshot?.CollectorMode ?? "Connected") : "Offline";

    public event EventHandler? SnapshotUpdated;
    public event EventHandler? SettingsUpdated;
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
            Application.Current?.Dispatcher.BeginInvoke(() => ToastReceived?.Invoke(this, alert));
        };
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        try
        {
            await _database.InitializeAsync(ct).ConfigureAwait(false);
            Settings = await _database.LoadSettingsAsync(ct).ConfigureAwait(false);
            ActiveTariff = await _database.GetActiveTariffAsync(ct).ConfigureAwait(false)
                ?? EvnReferenceSeeds.CreateDecision2892ReferenceSeed();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Initial DB load in UI encountered an issue; proceeding with defaults.");
        }

        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            _localizationService.SetLanguage(Settings.Language);
            _themeService.Initialize(Settings.Theme, Settings.ReduceMotion);
        });

        await _hostLauncher.EnsureCollectorRunningAsync(ct).ConfigureAwait(false);
        await PollOnceAsync(ct).ConfigureAwait(false);

        _pollCts = new CancellationTokenSource();
        _pollTask = Task.Run(() => PollLoopAsync(_pollCts.Token));
    }

    public IReadOnlyList<RollupBucket> GetLiveHistoryCopy()
    {
        lock (_lock)
        {
            return _liveHistory.ToList();
        }
    }

    public async Task SaveAndReloadSettingsAsync(AppSettings updated, CancellationToken ct = default)
    {
        Settings = updated;
        await _database.SaveSettingsAsync(updated, ct).ConfigureAwait(false);
        _ = await _ipc.ReloadConfigAsync(ct).ConfigureAwait(false);

        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            _themeService.SetThemePreference(updated.Theme);
            _themeService.SetReduceMotion(updated.ReduceMotion);
            if (!string.Equals(_localizationService.CurrentLanguage, updated.Language, StringComparison.OrdinalIgnoreCase))
            {
                _localizationService.SetLanguage(updated.Language);
            }
            SettingsUpdated?.Invoke(this, EventArgs.Empty);
        });
    }

    public async Task SetSamplingPolicyAsync(SamplingPolicy policy, CancellationToken ct = default)
    {
        Settings = Settings with { SamplingPolicy = policy };
        await _database.SaveSettingsAsync(Settings, ct).ConfigureAwait(false);
        await _ipc.SetSamplingProfileAsync(policy, ct).ConfigureAwait(false);
        await Application.Current.Dispatcher.InvokeAsync(() => SettingsUpdated?.Invoke(this, EventArgs.Empty));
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
            _ = Application.Current?.Dispatcher.BeginInvoke(() => SnapshotUpdated?.Invoke(this, EventArgs.Empty));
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
            _ = Application.Current?.Dispatcher.BeginInvoke(() => SnapshotUpdated?.Invoke(this, EventArgs.Empty));
        }

        return ok;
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

            ActiveTariff = outcome.Schedule;
            if (CurrentSnapshot is not null)
            {
                CurrentSnapshot = CurrentSnapshot with { ActiveTariff = outcome.Schedule };
            }
            _ = Application.Current?.Dispatcher.BeginInvoke(() => SnapshotUpdated?.Invoke(this, EventArgs.Empty));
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
                Log.Debug("PollLoopAsync did not finish within 2s before ShutdownServiceAsync.");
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
            _ = Application.Current?.Dispatcher.BeginInvoke(() => SnapshotUpdated?.Invoke(this, EventArgs.Empty));
            return stopped;
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or TimeoutException)
        {
            Log.Debug(ex, "IPC pipe closed during service shutdown.");
            IsConnected = false;
            IsMonitoringPaused = false;
            _ = Application.Current?.Dispatcher.BeginInvoke(() => SnapshotUpdated?.Invoke(this, EventArgs.Empty));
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
                await PollOnceAsync(ct).ConfigureAwait(false);
                cycle++;

                if (cycle % 5 == 0)
                {
                    bool gameActive = _gameDetector.IsFullscreenAppActive();
                    IsFullscreenGameActive = gameActive;
                    if (Settings.ReduceMotionInFullscreenGame)
                    {
                        _ = Application.Current?.Dispatcher.BeginInvoke(() => _themeService.SetFullscreenReduced(gameActive));
                    }
                    else
                    {
                        _ = Application.Current?.Dispatcher.BeginInvoke(() => _themeService.SetFullscreenReduced(false));
                    }
                }

                if (cycle % 15 == 0)
                {
                    await RefreshBillingSummarySafeAsync(ct).ConfigureAwait(false);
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

        _ = Application.Current?.Dispatcher.BeginInvoke(() => SnapshotUpdated?.Invoke(this, EventArgs.Empty));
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
