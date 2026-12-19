using System.Collections.Concurrent;
using WattScope.Core.Enums;
using WattScope.Core.Formatting;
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

    private string _language;
    private DateTimeOffset? _spikeStartedUtc;

    public event EventHandler<AlertNotification>? AlertRaised;

    public NotificationService(
        IEnumerable<IAlertSink>? sinks = null,
        Func<DateTimeOffset>? clock = null,
        int maxHistory = 200,
        string language = "vi-VN")
    {
        if (sinks is not null)
        {
            _sinks.AddRange(sinks);
        }
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _maxHistory = Math.Max(10, maxHistory);
        _language = string.IsNullOrWhiteSpace(language) ? "vi-VN" : language;
    }

    public void SetLanguage(string language)
    {
        if (!string.IsNullOrWhiteSpace(language))
        {
            Volatile.Write(ref _language, language);
        }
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
        var lang = Volatile.Read(ref _language);
        var vi = WattScopeFormatter.IsVietnamese(lang);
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
                var kwhStr = WattScopeFormatter.FormatKwh((double)currentCycleBilling.TotalPcEnergyKwh, lang);
                var costStr = WattScopeFormatter.FormatVnd(currentCycleBilling.TotalCostIncVatVnd, lang);
                TryQueueAlert(
                    fired,
                    AlertKind.Budget100,
                    AlertSeverity.Critical,
                    vi ? "Đã đạt 100% ngân sách điện" : "Monthly Electricity Budget Reached",
                    vi
                        ? $"Tiêu thụ chu kỳ đã đạt {kwhStr} ({costStr})."
                        : $"Cycle consumption reached {kwhStr} ({costStr}).",
                    nowUtc,
                    "budget-100",
                    policy);
            }
            else if (maxRatio >= 0.80)
            {
                var kwhStr = WattScopeFormatter.FormatKwh((double)currentCycleBilling.TotalPcEnergyKwh, lang);
                var costStr = WattScopeFormatter.FormatVnd(currentCycleBilling.TotalCostIncVatVnd, lang);
                TryQueueAlert(
                    fired,
                    AlertKind.Budget80,
                    AlertSeverity.Warning,
                    vi ? "Cảnh báo đạt 80% ngân sách điện" : "80% Electricity Budget Warning",
                    vi
                        ? $"Tiêu thụ chu kỳ đã đạt {maxRatio * 100.0:F0}% ngưỡng ({kwhStr} / {costStr})."
                        : $"Cycle consumption reached {maxRatio * 100.0:F0}% of budget ({kwhStr} / {costStr}).",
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
                var totalStr = WattScopeFormatter.FormatWatts(breakdown.PTotalWatts, lang);
                var thresholdStr = WattScopeFormatter.FormatWatts(policy.PowerSpikeWatts, lang);
                TryQueueAlert(
                    fired,
                    AlertKind.PowerSpike,
                    AlertSeverity.Warning,
                    vi ? "Công suất tăng cao liên tục" : "Sustained Power Spike",
                    vi
                        ? $"Tổng công suất đạt {totalStr}, vượt ngưỡng {thresholdStr} trong {(nowUtc - started).TotalSeconds:F0} giây."
                        : $"Total power reached {totalStr}, exceeding {thresholdStr} for {(nowUtc - started).TotalSeconds:F0}s.",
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
                    isMeter
                        ? (vi ? "Mất kết nối thiết bị đo điện" : "Smart Meter Offline")
                        : (vi ? "Mất tín hiệu cảm biến" : "Sensor Disconnected"),
                    string.IsNullOrWhiteSpace(cap.DiagnosticDetail)
                        ? cap.ComponentName
                        : $"{cap.ComponentName}: {cap.DiagnosticDetail}",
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
        var vi = WattScopeFormatter.IsVietnamese(Volatile.Read(ref _language));
        TryQueueAlert(
            fired,
            AlertKind.TariffUpdated,
            AlertSeverity.Info,
            vi ? "Đã cập nhật biểu giá điện EVN" : "EVN Tariff Updated",
            vi
                ? $"Đã áp dụng biểu giá {outcome.Schedule.VersionId} từ {outcome.SourceUrl}."
                : $"Applied tariff schedule {outcome.Schedule.VersionId} from {outcome.SourceUrl}.",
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
        var vi = WattScopeFormatter.IsVietnamese(Volatile.Read(ref _language));
        var severity = outcome.Status is TariffUpdateStatus.Updated or TariffUpdateStatus.AlreadyUpToDate
            ? AlertSeverity.Info
            : AlertSeverity.Warning;

        var (title, message) = outcome.Status switch
        {
            TariffUpdateStatus.Updated => (
                vi ? "Đã cập nhật biểu giá điện EVN" : "EVN Tariff Updated",
                vi
                    ? $"Đã áp dụng biểu giá {outcome.Schedule?.VersionId ?? "mới"} từ {outcome.SourceUrl}."
                    : $"Applied tariff schedule {outcome.Schedule?.VersionId ?? "latest"} from {outcome.SourceUrl}."),
            TariffUpdateStatus.AlreadyUpToDate => (
                vi ? "Biểu giá EVN đang là mới nhất" : "EVN Tariff Is Up to Date",
                $"{outcome.Schedule?.VersionId ?? "EVN"} — {outcome.Message}"),
            TariffUpdateStatus.OfflineCachedFallback => (
                vi ? "Không thể kết nối EVN — đang dùng bản lưu trữ" : "EVN Unreachable — Using Cached Tariff",
                $"{outcome.Schedule?.VersionId ?? "Cached"} — {outcome.Message}"),
            TariffUpdateStatus.UnverifiedRejected => (
                vi ? "Từ chối biểu giá chưa xác minh" : "Unverified Tariff Rejected",
                outcome.Message),
            _ => (
                vi ? "Kiểm tra biểu giá điện không thành công" : "Tariff Check Failed",
                string.IsNullOrWhiteSpace(outcome.Message)
                    ? (vi ? "Không thể kiểm tra cập nhật giá điện." : "Unable to check for electricity tariff updates.")
                    : outcome.Message)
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
        var vi = WattScopeFormatter.IsVietnamese(Volatile.Read(ref _language));
        var severity = report.Passed ? AlertSeverity.Warning : AlertSeverity.Critical;
        var title = report.Passed
            ? (vi ? "Đã tự động khôi phục dữ liệu từ bản sao lưu" : "Database Auto-Restored from Backup")
            : (vi ? "Cảnh báo lỗi toàn vẹn cơ sở dữ liệu" : "Database Integrity Alert");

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
