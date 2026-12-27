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
using WattScope.Core.Runtime;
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
    private const string SingleInstanceMutexName = @"Local\WattScope.UI.SingleInstance";
    private const string ActivateEventName = @"Local\WattScope.UI.ActivateEvent";

    private ServiceProvider? _services;
    private TaskbarIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private MiniMonitorWindow? _miniWindow;
    private Mutex? _uiSingleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private CancellationTokenSource? _activationListenerCts;
    private bool _isExiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

        _uiSingleInstanceMutex = new Mutex(initiallyOwned: true, name: SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            if (!startMinimized)
            {
                try
                {
                    using var evt = EventWaitHandle.OpenExisting(ActivateEventName);
                    evt.Set();
                }
                catch
                {
                }
            }
            Shutdown();
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activationListenerCts = new CancellationTokenSource();
        StartSingleInstanceActivationListener(_activationListenerCts.Token);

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
        await store.InitializeAsync(startUiActive: !startMinimized);

        InitializeTrayIcon(store, _services.GetRequiredService<LocalizationService>());

        if (!startMinimized)
        {
            if (!store.Settings.FirstRunCompleted && !store.WasMigratedFromV1)
            {
                var firstRun = _services.GetRequiredService<FirstRunWindow>();
                firstRun.ShowDialog();
            }

            ShowMainWindow();
        }

        if (store.Settings.ShowMiniMonitor)
        {
            ShowMiniMonitor();
        }

        SyncUiPollingState();
        if (startMinimized)
        {
            ScheduleMemoryTrim(compactGc: true);
        }
    }

    private void StartSingleInstanceActivationListener(CancellationToken ct)
    {
        _ = Task.Run(() =>
        {
            WaitHandle[] handles = [_activateEvent!, ct.WaitHandle];
            while (!ct.IsCancellationRequested)
            {
                int signaled = WaitHandle.WaitAny(handles);
                if (signaled == 0)
                {
                    Dispatcher.BeginInvoke((Action)ShowMainWindow);
                }
                else
                {
                    break;
                }
            }
        }, ct);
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

        // Transient MainWindow + 5 Primary Page VMs + FirstRunWindow so closing UI frees WPF visual tree & RAM
        services.AddTransient<OverviewViewModel>();
        services.AddTransient<DevicesViewModel>();
        services.AddTransient<HistoryViewModel>();
        services.AddTransient<BillingPageViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<MainViewModel>();
        services.AddTransient<MainWindow>();

        services.AddTransient<FirstRunViewModel>();
        services.AddTransient<FirstRunWindow>();

        services.AddTransient<MiniMonitorViewModel>();
        services.AddTransient<MiniMonitorWindow>();
    }

    private void InitializeTrayIcon(AppStateStore store, LocalizationService loc)
    {
        var menu = new ContextMenu();

        var openItem = new MenuItem { Header = loc.Get("Tray.OpenUi") };
        openItem.Click += (_, _) => ShowMainWindow();

        var todayItem = new MenuItem { Header = loc.Get("Tray.ViewTodayStats") };
        todayItem.Click += (_, _) => ShowMainWindow(NavPage.History);

        var miniItem = new MenuItem { Header = loc.Get("Tray.ToggleMini") };
        miniItem.Click += (_, _) => ToggleMiniMonitor();

        var samplingMenu = new MenuItem { Header = loc.Get("Tray.Sampling") };
        var samplingItems = new List<(SamplingPolicy Policy, MenuItem Item)>();
        foreach (var policy in Enum.GetValues<SamplingPolicy>())
        {
            var pItem = new MenuItem { Header = loc.LocalizeSamplingPolicy(policy) };
            pItem.Click += async (_, _) => await store.SetSamplingPolicyAsync(policy);
            samplingMenu.Items.Add(pItem);
            samplingItems.Add((policy, pItem));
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

        var closeUiItem = new MenuItem { Header = loc.Get("Tray.CloseUiKeepBg") };
        closeUiItem.Click += (_, _) => UnloadMainWindow();

        var exitKeepBgItem = new MenuItem { Header = loc.Get("Tray.Exit") };
        exitKeepBgItem.Click += (_, _) => ExitApplication(stopCollector: false);

        var stopServiceItem = new MenuItem { Header = loc.Get("Tray.StopService") };
        stopServiceItem.Click += (_, _) => ExitApplication(stopCollector: true);

        menu.Items.Add(openItem);
        menu.Items.Add(todayItem);
        menu.Items.Add(miniItem);
        menu.Items.Add(samplingMenu);
        menu.Items.Add(new Separator());
        menu.Items.Add(pauseItem);
        menu.Items.Add(resumeItem);
        menu.Items.Add(tariffItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(closeUiItem);
        menu.Items.Add(exitKeepBgItem);
        menu.Items.Add(stopServiceItem);

        _trayIcon = new TaskbarIcon
        {
            Icon = TrayIconGenerator.CreateWattScopeTrayIcon(),
            ToolTipText = store.TrayTooltipText,
            ContextMenu = menu,
            MenuActivation = H.NotifyIcon.Core.PopupActivationMode.RightClick,
            NoLeftClickDelay = true
        };
        _trayIcon.TrayMouseDoubleClick += (_, _) => ShowMainWindow();
        _trayIcon.ForceCreate(enablesEfficiencyMode: false);

        loc.LanguageChanged += (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                openItem.Header = loc.Get("Tray.OpenUi");
                todayItem.Header = loc.Get("Tray.ViewTodayStats");
                miniItem.Header = loc.Get("Tray.ToggleMini");
                samplingMenu.Header = loc.Get("Tray.Sampling");
                foreach (var (policy, item) in samplingItems)
                {
                    item.Header = loc.LocalizeSamplingPolicy(policy);
                }
                pauseItem.Header = loc.Get("Tray.PauseMonitoring");
                resumeItem.Header = loc.Get("Tray.ResumeMonitoring");
                tariffItem.Header = loc.Get("Tray.CheckTariff");
                closeUiItem.Header = loc.Get("Tray.CloseUiKeepBg");
                exitKeepBgItem.Header = loc.Get("Tray.Exit");
                stopServiceItem.Header = loc.Get("Tray.StopService");
            });
        };

        store.TrayStatusUpdated += (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                pauseItem.IsEnabled = !store.IsMonitoringPaused && !store.IsServiceStopped;
                resumeItem.IsEnabled = store.IsMonitoringPaused;
                if (_trayIcon is not null)
                {
                    _trayIcon.ToolTipText = store.TrayTooltipText;
                }
            });
        };
    }

    private void ShowMainWindow() => ShowMainWindow(null);

    private void ShowMainWindow(NavPage? navigateTo)
    {
        if (_services is null || _isExiting)
        {
            return;
        }

        if (_mainWindow is null)
        {
            _mainWindow = _services.GetRequiredService<MainWindow>();
            if (_mainWindow.DataContext is MainViewModel vm)
            {
                vm.ToggleMiniMonitorRequested += (_, _) => ToggleMiniMonitor();
            }

            _mainWindow.Closed += (_, _) =>
            {
                _mainWindow = null;
                _services?.GetRequiredService<AppStateStore>().ClearLiveVisualCache();
                SyncUiPollingState();
            };
        }

        if (navigateTo.HasValue && _mainWindow.DataContext is MainViewModel mainVm)
        {
            mainVm.NavigateCommand.Execute(navigateTo.Value);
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
        SyncUiPollingState();
    }

    public void RequestUnloadMainWindow() => UnloadMainWindow();

    public void RequestExitKeepBackground() => ExitApplication(stopCollector: false);

    public void RequestStopMonitoringAndExit() => ExitApplication(stopCollector: true);

    private void UnloadMainWindow()
    {
        if (_mainWindow is not null)
        {
            _mainWindow.AllowRealClose = true;
            _mainWindow.Close();
            _mainWindow = null;
        }
        _services?.GetRequiredService<AppStateStore>().ClearLiveVisualCache();
        SyncUiPollingState();
        ScheduleMemoryTrim(compactGc: true);
    }

    private void ShowMiniMonitor()
    {
        if (_services is null || _isExiting)
        {
            return;
        }

        if (_miniWindow is null)
        {
            _miniWindow = _services.GetRequiredService<MiniMonitorWindow>();
            if (_miniWindow.DataContext is MiniMonitorViewModel miniVm)
            {
                miniVm.ExpandMainRequested += (_, _) => ShowMainWindow();
                miniVm.HideMiniRequested += (_, _) => HideMiniMonitor();
            }
            _miniWindow.Closed += (_, _) =>
            {
                _miniWindow = null;
                SyncUiPollingState();
            };
        }

        if (!_miniWindow.IsVisible)
        {
            _miniWindow.Show();
        }
        SyncUiPollingState();
    }

    private void HideMiniMonitor()
    {
        if (_miniWindow is not null)
        {
            _miniWindow.Close();
            _miniWindow = null;
        }
        SyncUiPollingState();
    }

    private void ToggleMiniMonitor()
    {
        if (_miniWindow is { IsVisible: true })
        {
            HideMiniMonitor();
        }
        else
        {
            ShowMiniMonitor();
        }
    }

    private void SyncUiPollingState()
    {
        if (_services is null)
        {
            return;
        }

        bool anyVisible = (_mainWindow is { IsVisible: true }) || (_miniWindow is { IsVisible: true });
        _services.GetRequiredService<AppStateStore>().SetUiActive(anyVisible);
        if (!anyVisible)
        {
            ScheduleMemoryTrim(compactGc: true);
        }
    }

    private static void ScheduleMemoryTrim(bool compactGc)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350).ConfigureAwait(false);
                var result = MemoryTrimmer.TrimWorkingSet(compactGc);
                // Second lightweight trim after WPF/DWM finishes releasing closed window render surfaces
                await Task.Delay(2200).ConfigureAwait(false);
                var followUp = MemoryTrimmer.TrimWorkingSet(compactGc: false);
                Log.Debug(
                    "UI WorkingSet trim: Succeeded={Succeeded}, Before={BeforeMb:F1} MB, After={AfterMb:F1} MB, Final={FinalMb:F1} MB, Private={PrivMb:F1} MB",
                    result.Succeeded,
                    result.WorkingSetBeforeBytes / (1024.0 * 1024.0),
                    result.WorkingSetAfterBytes / (1024.0 * 1024.0),
                    followUp.WorkingSetAfterBytes / (1024.0 * 1024.0),
                    followUp.PrivateMemoryBytes / (1024.0 * 1024.0));
            }
            catch
            {
            }
        });
    }

    private async void ExitApplication(bool stopCollector)
    {
        if (_isExiting)
        {
            return;
        }
        _isExiting = true;

        try
        {
            _activationListenerCts?.Cancel();
        }
        catch
        {
        }

        if (stopCollector && _services is not null)
        {
            try
            {
                await _services.GetRequiredService<AppStateStore>().StopMonitoringServiceAsync();
            }
            catch
            {
            }
        }

        if (_mainWindow is not null)
        {
            _mainWindow.AllowRealClose = true;
            _mainWindow.Close();
            _mainWindow = null;
        }
        if (_miniWindow is not null)
        {
            _miniWindow.Close();
            _miniWindow = null;
        }

        _trayIcon?.Dispose();
        _trayIcon = null;

        if (_services is not null)
        {
            await _services.DisposeAsync();
        }
        _activateEvent?.Dispose();
        _uiSingleInstanceMutex?.Dispose();
        await Log.CloseAndFlushAsync();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activationListenerCts?.Cancel();
        _activationListenerCts?.Dispose();
        _trayIcon?.Dispose();
        _services?.Dispose();
        _activateEvent?.Dispose();
        _uiSingleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
