using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Serilog;
using WattScope.Analytics;
using WattScope.BillingEngine;
using WattScope.Calibration;
using WattScope.Core.Constants;
using WattScope.Core.Interfaces;
using WattScope.Database;
using WattScope.Hardware;
using WattScope.Notifications;
using WattScope.PowerEstimator;
using WattScope.SmartMeter;
using WattScope.TariffUpdater;
using WattScope.Telemetry;

namespace WattScope.BackgroundService;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        bool isWindowsService = WindowsServiceHelpers.IsWindowsService();
        var options = HostRuntimeOptions.Parse(args, isWindowsServiceOverride: isWindowsService ? true : null);

        Directory.CreateDirectory(options.DataDirectory);
        Directory.CreateDirectory(options.LogsDirectory);
        Directory.CreateDirectory(options.BackupsDirectory);

        var logPathPattern = Path.Combine(options.LogsDirectory, "wattscope-service-.log");
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.FromLogContext()
            .WriteTo.File(
                logPathPattern,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                shared: true)
            .CreateLogger();

        try
        {
            if (!options.IsServiceMode && HostRuntimeOptions.IsWindowsServiceActiveOrStarting(PipeConstants.WindowsServiceName))
            {
                Log.Information(
                    "Windows Service '{ServiceName}' is already running or starting; exiting user-mode host cleanly to avoid DB/IPC race.",
                    PipeConstants.WindowsServiceName);
                return 0;
            }

            using var singleInstance = SingleInstanceMutexGuard.TryAcquire(PipeConstants.BackgroundHostMutexName);
            if (!singleInstance.IsAcquired)
            {
                Log.Information(
                    "Another WattScope background host instance already holds mutex '{MutexName}'; exiting cleanly.",
                    PipeConstants.BackgroundHostMutexName);
                return 0;
            }

            using var host = CreateHostBuilder(args, options).Build();
            await host.RunAsync().ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "WattScope.BackgroundService terminated unexpectedly.");
            if (Environment.UserInteractive && !options.IsServiceMode)
            {
                Console.Error.WriteLine($"WattScope.BackgroundService fatal error: {ex.Message}");
            }
            return 1;
        }
        finally
        {
            await Log.CloseAndFlushAsync().ConfigureAwait(false);
        }
    }

    public static IHostBuilder CreateHostBuilder(string[] args, HostRuntimeOptions options)
    {
        return Host.CreateDefaultBuilder(args)
            .UseWindowsService(o =>
            {
                o.ServiceName = PipeConstants.WindowsServiceName;
            })
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
            })
            .ConfigureServices((_, services) =>
            {
                services.AddSingleton(options);

                // Hardware & Telemetry
                services.AddSingleton<IHardwareSensorProvider>(_ => new CompositeHardwareProvider());
                services.AddSingleton<ITelemetryNormalizer, TelemetryNormalizer>();
                services.AddSingleton<TopologyAndFaultTracker>();

                // Power, Billing, Tariff & Calibration
                services.AddSingleton<IPowerEstimator, PowerBreakdownEstimator>();
                services.AddSingleton<IBillingEngine, VietnamBillingEngine>();
                services.AddSingleton<ITariffUpdater>(_ => new EvnTariffUpdater(new TariffUpdaterOptions
                {
                    CacheFilePath = options.TariffCachePath
                }));
                services.AddSingleton<ICalibrationService>(_ => new CalibrationService(new CalibrationServiceOptions
                {
                    PersistenceFilePath = options.CalibrationFilePath
                }));

                // Database
                services.AddSingleton<ITelemetryDatabase>(_ => new SqliteTelemetryDatabase(
                    options.DatabasePath,
                    options.BackupsDirectory));

                // Smart Meter & Cross-Session Secrets
                services.AddSingleton<ISmartMeterSecretStore>(_ => new CrossSessionSecretStore(
                    isServiceMode: options.IsServiceMode,
                    secretsFilePath: options.SecretsFilePath));
                services.AddSingleton<SmartMeterClientFactory>(sp => new SmartMeterClientFactory(
                    sp.GetRequiredService<ISmartMeterSecretStore>()));

                // Analytics, Power State & Notifications
                services.AddSingleton<IProcessMetricsSource>(_ => new WindowsProcessMetricsSource());
                services.AddSingleton<IAppEnergyProfiler>(sp => new AppEnergyProfiler(
                    sp.GetRequiredService<IProcessMetricsSource>()));
                services.AddSingleton<PowerStateDetector>();
                services.AddSingleton<AnalyticsQueryService>();
                services.AddSingleton<EnergyForecasterAndSimulator>();
                services.AddSingleton<SmartInsightsAdvisor>();
                services.AddSingleton<INotificationService>(_ => new NotificationService());

                // IPC & Lifecycle
                services.AddSingleton<IWattScopeIpcServer>(_ => new NamedPipeIpcServer(PipeConstants.TelemetryPipeName));
                services.AddSingleton<SystemLifecycleMonitor>();

                // Main Hosted Worker
                services.AddHostedService<MonitoringHostedService>();
            });
    }
}
