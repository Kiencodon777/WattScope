using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WattScope.Core.Enums;
using WattScope.Core.Models;
using WattScope.Notifications;
using WattScope.UI.Services;

namespace WattScope.UI.ViewModels;

public sealed partial class BudgetsAlertsViewModel : ObservableObject, IPageActivatable
{
    private readonly AppStateStore _store;
    private readonly NotificationService _notifications;
    private readonly InAppToastSink _toastSink;

    [ObservableProperty]
    private decimal _monthlyBudgetVnd = 500_000m;

    [ObservableProperty]
    private double _monthlyBudgetKwh = 200.0;

    [ObservableProperty]
    private double _powerSpikeWatts = 450.0;

    [ObservableProperty]
    private int _spikeDurationSeconds = 30;

    [ObservableProperty]
    private int _sensorDisconnectGraceSeconds = 15;

    [ObservableProperty]
    private int _cooldownMinutes = 30;

    [ObservableProperty]
    private bool _enableToast = true;

    [ObservableProperty]
    private bool _enableTrayBalloon = true;

    [ObservableProperty]
    private double _budgetProgressPercent;

    [ObservableProperty]
    private string _budgetUsageText = "0 / 200 kWh · 0 / 500,000 VNĐ";

    [ObservableProperty]
    private string _saveStatus = string.Empty;

    public ObservableCollection<AlertNotification> AlertHistory { get; } = [];

    public BudgetsAlertsViewModel(AppStateStore store, NotificationService notifications, InAppToastSink toastSink)
    {
        _store = store;
        _notifications = notifications;
        _toastSink = toastSink;

        LoadFromSettings();
        _store.SettingsUpdated += (_, _) => LoadFromSettings();
        _store.SnapshotUpdated += (_, _) => RefreshBudgetProgress();
        _notifications.AlertRaised += (_, _) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(RefreshAlertHistory);
        };
    }

    public Task OnActivatedAsync()
    {
        RefreshBudgetProgress();
        RefreshAlertHistory();
        return Task.CompletedTask;
    }

    private void LoadFromSettings()
    {
        var a = _store.Settings.Alerts;
        MonthlyBudgetVnd = a.MonthlyBudgetVnd;
        MonthlyBudgetKwh = a.MonthlyBudgetKwh;
        PowerSpikeWatts = a.PowerSpikeWatts;
        SpikeDurationSeconds = a.SpikeDurationSeconds;
        SensorDisconnectGraceSeconds = a.SensorDisconnectGraceSeconds;
        CooldownMinutes = a.CooldownMinutes;
        EnableToast = a.EnableToast;
        EnableTrayBalloon = a.EnableTrayBalloon;
        RefreshBudgetProgress();
    }

    private void RefreshBudgetProgress()
    {
        var snap = _store.CurrentSnapshot;
        if (snap is null)
        {
            return;
        }

        double kwhPct = MonthlyBudgetKwh > 0 ? (snap.MonthEnergyKwh / MonthlyBudgetKwh) * 100.0 : 0.0;
        double vndPct = MonthlyBudgetVnd > 0m ? (double)(snap.MonthCostVnd / MonthlyBudgetVnd) * 100.0 : 0.0;
        BudgetProgressPercent = Math.Clamp(Math.Max(kwhPct, vndPct), 0.0, 100.0);
        BudgetUsageText = $"{snap.MonthEnergyKwh:F2} / {MonthlyBudgetKwh:F0} kWh ({kwhPct:F0}%)  ·  {snap.MonthCostVnd:N0} / {MonthlyBudgetVnd:N0} VNĐ ({vndPct:F0}%)";
    }

    private void RefreshAlertHistory()
    {
        AlertHistory.Clear();
        foreach (var item in _notifications.GetRecentAlerts().Reverse())
        {
            AlertHistory.Add(item);
        }
    }

    [RelayCommand]
    private async Task SavePolicyAsync()
    {
        var policy = new AlertPolicy
        {
            MonthlyBudgetVnd = Math.Max(0m, MonthlyBudgetVnd),
            MonthlyBudgetKwh = Math.Max(0.0, MonthlyBudgetKwh),
            PowerSpikeWatts = Math.Max(0.0, PowerSpikeWatts),
            SpikeDurationSeconds = Math.Max(0, SpikeDurationSeconds),
            SensorDisconnectGraceSeconds = Math.Max(0, SensorDisconnectGraceSeconds),
            CooldownMinutes = Math.Max(0, CooldownMinutes),
            EnableToast = EnableToast,
            EnableTrayBalloon = EnableTrayBalloon
        };

        await _store.SaveAndReloadSettingsAsync(_store.Settings with { Alerts = policy });
        SaveStatus = "Budget & anti-spam alert policy saved.";
    }

    [RelayCommand]
    private async Task SendTestToastAsync()
    {
        var testAlert = new AlertNotification(
            Guid.NewGuid().ToString("N"),
            AlertKind.Budget80,
            AlertSeverity.Info,
            "WattScope Test Notification",
            "In-app translucent toast & system tray alert pipeline is active.",
            DateTimeOffset.UtcNow,
            "ui-test");

        await _toastSink.DispatchAsync(testAlert, _store.Settings.Alerts);
        RefreshAlertHistory();
    }
}
