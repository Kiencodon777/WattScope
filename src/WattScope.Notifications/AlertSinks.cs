using System.Collections.Concurrent;
using WattScope.Core.Enums;
using WattScope.Core.Models;

namespace WattScope.Notifications;

public interface IAlertSink
{
    Task DispatchAsync(AlertNotification alert, AlertPolicy policy, CancellationToken cancellationToken = default);
}

public sealed class InAppToastSink : IAlertSink
{
    private readonly ConcurrentQueue<AlertNotification> _recentToasts = new();
    private readonly int _maxRetained;

    public event EventHandler<AlertNotification>? ToastRequested;

    public InAppToastSink(int maxRetained = 50)
    {
        _maxRetained = Math.Max(1, maxRetained);
    }

    public Task DispatchAsync(AlertNotification alert, AlertPolicy policy, CancellationToken cancellationToken = default)
    {
        if (!policy.EnableToast)
        {
            return Task.CompletedTask;
        }

        _recentToasts.Enqueue(alert);
        while (_recentToasts.Count > _maxRetained && _recentToasts.TryDequeue(out _))
        {
        }

        ToastRequested?.Invoke(this, alert);
        return Task.CompletedTask;
    }

    public IReadOnlyList<AlertNotification> GetRecentToasts() => _recentToasts.ToArray();
}
