using System.IO;
using System.Windows;
using System.Windows.Controls;
using H.NotifyIcon;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using WattScope.Analytics;
using WattScope.BillingEngine;
using WattScope.Calibration;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Database;
using WattScope.Notifications;
using WattScope.PowerEstimator;
using WattScope.TariffUpdater;
using WattScope.UI.Services;
using WattScope.UI.ViewModels;
using WattScope.UI.Windows;

namespace WattScope.UI;

public partial class App : Application
{
    private ServiceProvider? _services;
    private TaskbarIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private MiniMonitorWindow? _miniWindow;
    private Mutex? _uiSingleInstanceMutex;
    private bool _isExiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _uiSingleInstanceMutex = new Mutex(initiallyOwned: true, name: @"Local\WattScope.UI.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("WattScope is already running (check your System Tray).", "WattScope", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        var logsDir = WattScopePaths.ResolveLogsDirectory();
        Directory.CreateDirectory(logsDir);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                Path.Combine(logsDir, "wattscope-ui-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                shared: true)
            .CreateLogger();

        var services = new ServiceCollection();
        ConfigureServices(services);
        _services = services.BuildServiceProvider();

        var store = _services.GetRequiredService<AppStateStore>();
        await store.InitializeAsync();

        var mainVm = _services.GetRequiredService<MainViewModel>();
        _mainWindow = _services.GetRequiredService<MainWindow>();
        _miniWindow = _services.GetRequiredService<MiniMonitorWindow>();

        mainVm.ToggleMiniMonitorRequested += (_, _) => ToggleMiniMonitor();
        var miniVm = _services.GetRequiredService<MiniMonitorViewModel>();
        miniVm.ExpandMainRequested += (_, _) => ShowMainWindow();
        miniVm.HideMiniRequested += (_, _) => _miniWindow?.Hide();

        InitializeTrayIcon(store, _services.GetRequiredService<LocalizationService>(), mainVm);

        bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            _mainWindow.Show();
        }

        if (store.Settings.ShowMiniMonitor)
        {
            _miniWindow.Show();
        }
    }

    private void ConfigureServices(IServiceCollection services)
    {
        var dbPath = WattScopePaths.ResolveDatabasePath();
        var dataDir = Path.GetDirectoryName(dbPath)!;
        var backupDir = Path.Combine(dataDir, "backups");

        services.AddSingleton<IpcPipeClient>(_ => new IpcPipeClient(PipeConstants.TelemetryPipeName));
        services.AddSingleton<IWattScopeIpcClient>(sp => sp.GetRequiredService<IpcPipeClient>());
        services.AddSingleton<SqliteTelemetryDatabase>(_ => new SqliteTelemetryDatabase(dbPath, backupDir));
        services.AddSingleton<ITelemetryDatabase>(sp => sp.GetRequiredService<SqliteTelemetryDatabase>());

        services.AddSingleton<IBillingEngine, VietnamBillingEngine>();
        services.AddSingleton<IPowerEstimator, PowerBreakdownEstimator>();
        services.AddSingleton<ITariffUpdater>(_ => new EvnTariffUpdater(new TariffUpdaterOptions
        {
            CacheFilePath = Path.Combine(dataDir, "tariff-cache.json")
        }));
        services.AddSingleton<ICalibrationService>(_ => new CalibrationService(new CalibrationServiceOptions
        {
            PersistenceFilePath = Path.Combine(dataDir, "calibration.json")
        }));

        services.AddSingleton<AnalyticsQueryService>();
        services.AddSingleton<EnergyForecasterAndSimulator>();
        services.AddSingleton<SmartInsightsAdvisor>();
        services.AddSingleton<ReportExporter>();

        services.AddSingleton<InAppToastSink>();
        services.AddSingleton<TrayIconBalloonSink>(_ => new TrayIconBalloonSink(() => _trayIcon));
        services.AddSingleton<NotificationService>(sp =>
        {
            var svc = new NotificationService();
            svc.RegisterSink(sp.GetRequiredService<InAppToastSink>());
            svc.RegisterSink(sp.GetRequiredService<TrayIconBalloonSink>());
            return svc;
        });
        services.AddSingleton<INotificationService>(sp => sp.GetRequiredService<NotificationService>());

        services.AddSingleton<ThemeService>();
        services.AddSingleton<LocalizationService>();
        services.AddSingleton<FullscreenGameDetector>();
        services.AddSingleton<BackgroundHostLauncher>();
        services.AddSingleton<AppStateStore>();

        // 14 Page ViewModels + Main + MiniMonitor
        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<ComponentsViewModel>();
        services.AddSingleton<PowerFlowViewModel>();
        services.AddSingleton<ApplicationsViewModel>();
        services.AddSingleton<TimelineViewModel>();
        services.AddSingleton<BillingViewModel>();
        services.AddSingleton<TariffManagerViewModel>();
        services.AddSingleton<ForecastSimulatorViewModel>();
        services.AddSingleton<SmartMetersViewModel>();
        services.AddSingleton<CalibrationViewModel>();
        services.AddSingleton<InsightsViewModel>();
        services.AddSingleton<BudgetsAlertsViewModel>();
        services.AddSingleton<DiagnosticsViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MiniMonitorViewModel>();

        services.AddSingleton<MainWindow>();
        services.AddSingleton<MiniMonitorWindow>();
    }

    private void InitializeTrayIcon(AppStateStore store, LocalizationService loc, MainViewModel mainVm)
    {
        var menu = new ContextMenu();

        var showItem = new MenuItem { Header = loc.Get("Tray.ShowHide") };
        showItem.Click += (_, _) => ToggleMainWindow();

        var todayItem = new MenuItem { Header = loc.Get("Tray.ViewTodayStats") };
        todayItem.Click += (_, _) =>
        {
            ShowMainWindow();
            mainVm.NavigateCommand.Execute(NavPage.Timeline);
        };

        var miniItem = new MenuItem { Header = loc.Get("Tray.ToggleMini") };
        miniItem.Click += (_, _) => ToggleMiniMonitor();

        var samplingMenu = new MenuItem { Header = loc.Get("Tray.Sampling") };
        foreach (var policy in Enum.GetValues<SamplingPolicy>())
        {
            var pItem = new MenuItem { Header = policy.ToString() };
            pItem.Click += async (_, _) => await store.SetSamplingPolicyAsync(policy);
            samplingMenu.Items.Add(pItem);
        }

        var pauseItem = new MenuItem
        {
            Header = loc.Get("Tray.PauseMonitoring"),
            IsEnabled = !store.IsMonitoringPaused
        };
        pauseItem.Click += async (_, _) => await store.PauseMonitoringAsync();

        var resumeItem = new MenuItem
        {
            Header = loc.Get("Tray.ResumeMonitoring"),
            IsEnabled = store.IsMonitoringPaused
        };
        resumeItem.Click += async (_, _) => await store.ResumeMonitoringAsync();

        var tariffItem = new MenuItem { Header = loc.Get("Tray.CheckTariff") };
        tariffItem.Click += async (_, _) => await store.CheckTariffFromTrayAsync();

        var stopServiceItem = new MenuItem { Header = loc.Get("Tray.StopService") };
        stopServiceItem.Click += async (_, _) =>
        {
            await store.StopMonitoringServiceAsync();
            ExitApplication();
        };

        var exitItem = new MenuItem { Header = loc.Get("Tray.Exit") };
        exitItem.Click += (_, _) => ExitApplication();

        menu.Items.Add(showItem);
        menu.Items.Add(todayItem);
        menu.Items.Add(miniItem);
        menu.Items.Add(samplingMenu);
        menu.Items.Add(new Separator());
        menu.Items.Add(pauseItem);
        menu.Items.Add(resumeItem);
        menu.Items.Add(tariffItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(stopServiceItem);
        menu.Items.Add(exitItem);

        _trayIcon = new TaskbarIcon
        {
            Icon = TrayIconGenerator.CreateWattScopeTrayIcon(),
            ToolTipText = "WattScope – PC Energy Monitor",
            ContextMenu = menu
        };
        _trayIcon.TrayMouseDoubleClick += (_, _) => ShowMainWindow();

        loc.LanguageChanged += (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                showItem.Header = loc.Get("Tray.ShowHide");
                todayItem.Header = loc.Get("Tray.ViewTodayStats");
                miniItem.Header = loc.Get("Tray.ToggleMini");
                samplingMenu.Header = loc.Get("Tray.Sampling");
                pauseItem.Header = loc.Get("Tray.PauseMonitoring");
                resumeItem.Header = loc.Get("Tray.ResumeMonitoring");
                tariffItem.Header = loc.Get("Tray.CheckTariff");
                stopServiceItem.Header = loc.Get("Tray.StopService");
                exitItem.Header = loc.Get("Tray.Exit");
            });
        };

        store.SnapshotUpdated += (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                pauseItem.IsEnabled = !store.IsMonitoringPaused;
                resumeItem.IsEnabled = store.IsMonitoringPaused;

                if (_trayIcon is null)
                {
                    return;
                }

                if (store.CurrentSnapshot is null)
                {
                    _trayIcon.ToolTipText = store.IsMonitoringPaused
                        ? "WattScope – PC Energy Monitor (Paused)"
                        : "WattScope – PC Energy Monitor";
                    return;
                }

                var s = store.CurrentSnapshot;
                var pausedSuffix = store.IsMonitoringPaused ? " (Paused)" : string.Empty;
                _trayIcon.ToolTipText = $"WattScope{pausedSuffix}: {s.Breakdown.PTotalWatts:F1} W | {s.TodayEnergyKwh:F3} kWh ({s.TodayCostVnd:N0} VNĐ)";
            });
        };
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }
        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }
        _mainWindow.Activate();
    }

    private void ToggleMainWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }
        if (_mainWindow.IsVisible)
        {
            _mainWindow.Hide();
        }
        else
        {
            ShowMainWindow();
        }
    }

    private void ToggleMiniMonitor()
    {
        if (_miniWindow is null)
        {
            return;
        }
        if (_miniWindow.IsVisible)
        {
            _miniWindow.Hide();
        }
        else
        {
            _miniWindow.Show();
        }
    }

    private async void ExitApplication()
    {
        if (_isExiting)
        {
            return;
        }
        _isExiting = true;

        if (_mainWindow is not null)
        {
            _mainWindow.AllowRealClose = true;
            _mainWindow.Close();
        }
        _miniWindow?.Close();
        _trayIcon?.Dispose();

        if (_services is not null)
        {
            await _services.DisposeAsync();
        }
        _uiSingleInstanceMutex?.Dispose();
        await Log.CloseAndFlushAsync();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        _services?.Dispose();
        _uiSingleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
