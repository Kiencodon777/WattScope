using System.Collections.Concurrent;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Notifications;

public sealed class NotificationService : INotificationService
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastFiredByRule = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _disconnectStartByDevice = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<AlertNotification> _history = new();
    private readonly List<IAlertSink> _sinks = new();
    private readonly object _stateLock = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly int _maxHistory;

    private DateTimeOffset? _spikeStartedUtc;

    public event EventHandler<AlertNotification>? AlertRaised;

    public NotificationService(IEnumerable<IAlertSink>? sinks = null, Func<DateTimeOffset>? clock = null, int maxHistory = 200)
    {
        if (sinks is not null)
        {
            _sinks.AddRange(sinks);
        }
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _maxHistory = Math.Max(10, maxHistory);
    }

    public void RegisterSink(IAlertSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (_stateLock)
        {
            if (!_sinks.Contains(sink))
            {
                _sinks.Add(sink);
            }
        }
    }

    public IReadOnlyList<AlertNotification> GetRecentAlerts() => _history.ToArray();

    public async Task<IReadOnlyList<AlertNotification>> EvaluateAlertsAsync(
        PowerBreakdown breakdown,
        BillingResult? currentCycleBilling,
        IReadOnlyList<SensorCapabilityEntry> capabilities,
        AlertPolicy policy,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var nowUtc = breakdown.TimestampUtc != default ? breakdown.TimestampUtc : _clock();
        var fired = new List<AlertNotification>();

        // 1. Budget Thresholds (80% / 100%)
        if (currentCycleBilling is not null)
        {
            var costRatio = policy.MonthlyBudgetVnd > 0m
                ? (double)(currentCycleBilling.TotalCostIncVatVnd / policy.MonthlyBudgetVnd)
                : 0.0;
            var kwhRatio = policy.MonthlyBudgetKwh > 0.0
                ? (double)currentCycleBilling.TotalPcEnergyKwh / policy.MonthlyBudgetKwh
                : 0.0;
            var maxRatio = Math.Max(costRatio, kwhRatio);

            if (maxRatio >= 1.0)
            {
                TryQueueAlert(
                    fired,
                    AlertKind.Budget100,
                    AlertSeverity.Critical,
                    "Ngân sách điện đạt 100% / Monthly Budget Reached",
                    $"Tiêu thụ chu kỳ đã đạt {currentCycleBilling.TotalPcEnergyKwh:F2} kWh ({currentCycleBilling.TotalCostIncVatVnd:N0} VNĐ).",
                    nowUtc,
                    "budget-100",
                    policy);
            }
            else if (maxRatio >= 0.80)
            {
                TryQueueAlert(
                    fired,
                    AlertKind.Budget80,
                    AlertSeverity.Warning,
                    "Cảnh báo 80% ngân sách điện / 80% Budget Warning",
                    $"Tiêu thụ chu kỳ đã đạt {maxRatio * 100.0:F0}% ngưỡng ({currentCycleBilling.TotalPcEnergyKwh:F2} kWh / {currentCycleBilling.TotalCostIncVatVnd:N0} VNĐ).",
                    nowUtc,
                    "budget-80",
                    policy);
            }
        }

        // 2. Sustained Power Spike
        if (policy.PowerSpikeWatts > 0 && breakdown.PTotalWatts >= policy.PowerSpikeWatts)
        {
            DateTimeOffset started;
            lock (_stateLock)
            {
                _spikeStartedUtc ??= nowUtc;
                started = _spikeStartedUtc.Value;
            }

            if ((nowUtc - started).TotalSeconds >= Math.Max(0, policy.SpikeDurationSeconds))
            {
                TryQueueAlert(
                    fired,
                    AlertKind.PowerSpike,
                    AlertSeverity.Warning,
                    "Công suất tăng đột biến / Sustained Power Spike",
                    $"Tổng công suất đạt {breakdown.PTotalWatts:F1} W vượt ngưỡng {policy.PowerSpikeWatts:F0} W trong {(nowUtc - started).TotalSeconds:F0}s.",
                    nowUtc,
                    "power-spike",
                    policy);
            }
        }
        else
        {
            lock (_stateLock)
            {
                _spikeStartedUtc = null;
            }
        }

        // 3. Sensor / Smart Meter Disconnection (only Error triggers alert; Sleeping/Unsupported/EstimatedOnly do not)
        var activeErrorDevices = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cap in capabilities)
        {
            if (cap.Availability != SensorAvailability.Error)
            {
                continue;
            }

            var isCritical = cap.Category is ComponentCategory.CpuPackage
                or ComponentCategory.GpuBoard
                or ComponentCategory.SmartMeter
                or ComponentCategory.Ups;
            if (!isCritical)
            {
                continue;
            }

            var key = $"{cap.ProviderName}:{cap.DeviceId}";
            activeErrorDevices.Add(key);
            var start = _disconnectStartByDevice.GetOrAdd(key, nowUtc);
            if ((nowUtc - start).TotalSeconds >= Math.Max(0, policy.SensorDisconnectGraceSeconds))
            {
                var isMeter = cap.Category is ComponentCategory.SmartMeter or ComponentCategory.Ups;
                TryQueueAlert(
                    fired,
                    isMeter ? AlertKind.SmartMeterOffline : AlertKind.SensorDisconnected,
                    AlertSeverity.Warning,
                    isMeter ? "Mất kết nối Smart Meter / Smart Meter Offline" : "Mất tín hiệu cảm biến / Sensor Disconnected",
                    $"{cap.ComponentName} ({cap.ProviderName}): {cap.DiagnosticDetail}",
                    nowUtc,
                    isMeter ? $"smartmeter-offline:{key}" : $"sensor-disconnect:{key}",
                    policy);
            }
        }

        foreach (var prevKey in _disconnectStartByDevice.Keys.ToList())
        {
            if (!activeErrorDevices.Contains(prevKey))
            {
                _disconnectStartByDevice.TryRemove(prevKey, out _);
            }
        }

        await DispatchBatchAsync(fired, policy, cancellationToken).ConfigureAwait(false);
        return fired;
    }

    public async Task<AlertNotification?> NotifyTariffUpdatedAsync(
        TariffUpdateOutcome outcome,
        AlertPolicy policy,
        CancellationToken cancellationToken = default)
    {
        if (outcome.Status != TariffUpdateStatus.Updated || outcome.Schedule is null)
        {
            return null;
        }

        var fired = new List<AlertNotification>(1);
        var nowUtc = _clock();
        TryQueueAlert(
            fired,
            AlertKind.TariffUpdated,
            AlertSeverity.Info,
            "Đã cập nhật biểu giá EVN / EVN Tariff Updated",
            $"Đã áp dụng biểu giá {outcome.Schedule.VersionId} từ {outcome.SourceUrl}.",
            nowUtc,
            $"tariff-updated:{outcome.Schedule.VersionId}",
            policy);

        await DispatchBatchAsync(fired, policy, cancellationToken).ConfigureAwait(false);
        return fired.FirstOrDefault();
    }

    public async Task<AlertNotification> NotifyTariffCheckResultAsync(
        TariffUpdateOutcome outcome,
        AlertPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(policy);
        cancellationToken.ThrowIfCancellationRequested();

        var nowUtc = _clock();
        var severity = outcome.Status is TariffUpdateStatus.Updated or TariffUpdateStatus.AlreadyUpToDate
            ? AlertSeverity.Info
            : AlertSeverity.Warning;

        var (title, message) = outcome.Status switch
        {
            TariffUpdateStatus.Updated => (
                "Đã cập nhật biểu giá EVN / EVN Tariff Updated",
                $"Đã áp dụng biểu giá {outcome.Schedule?.VersionId ?? "mới"} từ {outcome.SourceUrl}."),
            TariffUpdateStatus.AlreadyUpToDate => (
                "Biểu giá EVN đang là mới nhất / EVN Tariff Up to Date",
                $"{outcome.Schedule?.VersionId ?? "EVN"} — {outcome.Message}"),
            TariffUpdateStatus.OfflineCachedFallback => (
                "Không thể kết nối EVN — dùng biểu giá lưu trữ / EVN Offline Fallback",
                $"{outcome.Schedule?.VersionId ?? "Cached"} — {outcome.Message}"),
            TariffUpdateStatus.UnverifiedRejected => (
                "Từ chối biểu giá chưa xác minh / Unverified Tariff Rejected",
                outcome.Message),
            _ => (
                "Kiểm tra biểu giá điện thất bại / Tariff Check Failed",
                string.IsNullOrWhiteSpace(outcome.Message) ? "Không thể kiểm tra cập nhật giá điện." : outcome.Message)
        };

        var alert = new AlertNotification(
            Guid.NewGuid().ToString("N"),
            AlertKind.TariffUpdated,
            severity,
            title,
            message,
            nowUtc,
            $"tariff-check:{outcome.Status}");

        _history.Enqueue(alert);
        while (_history.Count > _maxHistory && _history.TryDequeue(out _))
        {
        }

        await DispatchBatchAsync([alert], policy, cancellationToken).ConfigureAwait(false);
        return alert;
    }

    public async Task<AlertNotification?> NotifyDatabaseIntegrityAsync(
        DatabaseIntegrityReport report,
        AlertPolicy policy,
        CancellationToken cancellationToken = default)
    {
        if (report.Passed && string.IsNullOrWhiteSpace(report.BackupRestoredPath))
        {
            return null;
        }

        var fired = new List<AlertNotification>(1);
        var nowUtc = _clock();
        var severity = report.Passed ? AlertSeverity.Warning : AlertSeverity.Critical;
        var title = report.Passed
            ? "Đã tự động khôi phục CSDL từ bản sao lưu / DB Auto-Restored"
            : "Lỗi toàn vẹn cơ sở dữ liệu / Database Integrity Alert";

        TryQueueAlert(
            fired,
            AlertKind.DatabaseIntegrity,
            severity,
            title,
            report.Detail,
            nowUtc,
            "db-integrity",
            policy);

        await DispatchBatchAsync(fired, policy, cancellationToken).ConfigureAwait(false);
        return fired.FirstOrDefault();
    }

    private void TryQueueAlert(
        List<AlertNotification> target,
        AlertKind kind,
        AlertSeverity severity,
        string title,
        string message,
        DateTimeOffset nowUtc,
        string ruleKey,
        AlertPolicy policy)
    {
        var cooldown = TimeSpan.FromMinutes(Math.Max(0, policy.CooldownMinutes));
        if (cooldown > TimeSpan.Zero
            && _lastFiredByRule.TryGetValue(ruleKey, out var lastUtc)
            && (nowUtc - lastUtc) < cooldown)
        {
            return;
        }

        _lastFiredByRule[ruleKey] = nowUtc;
        var alert = new AlertNotification(
            Guid.NewGuid().ToString("N"),
            kind,
            severity,
            title,
            message,
            nowUtc,
            ruleKey);

        target.Add(alert);
        _history.Enqueue(alert);
        while (_history.Count > _maxHistory && _history.TryDequeue(out _))
        {
        }
    }

    private async Task DispatchBatchAsync(
        IReadOnlyList<AlertNotification> alerts,
        AlertPolicy policy,
        CancellationToken cancellationToken)
    {
        if (alerts.Count == 0)
        {
            return;
        }

        IAlertSink[] sinksSnapshot;
        lock (_stateLock)
        {
            sinksSnapshot = _sinks.ToArray();
        }

        foreach (var alert in alerts)
        {
            AlertRaised?.Invoke(this, alert);
            foreach (var sink in sinksSnapshot)
            {
                try
                {
                    await sink.DispatchAsync(alert, policy, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // Sink failure must not crash background monitoring loop
                }
            }
        }
    }
}
