using System.Windows;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using WattScope.Core.Enums;
using WattScope.Core.Models;
using WattScope.Notifications;

namespace WattScope.UI.Services;

public sealed class TrayIconBalloonSink : IAlertSink
{
    private readonly Func<TaskbarIcon?> _trayIconAccessor;

    public TrayIconBalloonSink(Func<TaskbarIcon?> trayIconAccessor)
    {
        ArgumentNullException.ThrowIfNull(trayIconAccessor);
        _trayIconAccessor = trayIconAccessor;
    }

    public Task DispatchAsync(AlertNotification alert, AlertPolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alert);
        ArgumentNullException.ThrowIfNull(policy);

        if (!policy.EnableTrayBalloon || cancellationToken.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        var balloonIcon = alert.Severity switch
        {
            AlertSeverity.Critical => NotificationIcon.Error,
            AlertSeverity.Warning => NotificationIcon.Warning,
            _ => NotificationIcon.Info
        };

        void ShowCore()
        {
            try
            {
                var icon = _trayIconAccessor();
                if (icon is not null)
                {
                    icon.ShowNotification(alert.Title, alert.Message, balloonIcon);
                }
            }
            catch
            {
                // Tray icon may not be initialized or may already be disposed during shutdown.
            }
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(ShowCore);
        }
        else
        {
            ShowCore();
        }

        return Task.CompletedTask;
    }
}
