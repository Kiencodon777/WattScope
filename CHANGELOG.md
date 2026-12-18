# Changelog — WattScope – PC Energy Monitor

All notable changes in this project follow the Milestone `M1`–`M7` implementation lifecycle and subsequent continuation refinements.

## [1.0.1] - 2026-12-18 (Continuation Round)

### Added
- **System Tray Full Operations (`App.xaml.cs`, `AppStateStore.cs`, `NotificationService.cs`, `MonitoringHostedService.cs`, `SqliteTelemetryDatabase.cs`, `Strings.*.xaml`):**
  - Added IPC commands `PauseMonitoring`, `ResumeMonitoring`, and `ShutdownService` (`IpcCommands`, `IWattScopeIpcClient`, `NamedPipeIpcClient`, `IpcPipeClient`).
  - Added `EnergyGapReason.MonitoringPaused = 5` and non-extrapolating pause/resume lifecycle in `MonitoringHostedService` (preserving paused state across `SetSamplingProfile`, `ReloadConfig`, and OS `Suspend`/`Resume`, and closing any open `MonitoringPaused` gap on shutdown without resuming).
  - Added `ITelemetryDatabase.CheckpointWalAsync()` (`PRAGMA wal_checkpoint(TRUNCATE);`) invoked during clean shutdown and `WM_ENDSESSION`.
  - Expanded System Tray right-click menu with **Pause Monitoring**, **Resume Monitoring** (live enabled/disabled state + `(Paused)` tooltip synced via UI `Dispatcher`), **View Today's Stats** (opens MainWindow to Timeline), **Check Electricity Tariff** (with `NotificationService.NotifyTariffCheckResultAsync` balloon feedback), and **Stop Monitoring Service** (clean `ShutdownService` IPC + WAL checkpoint + marker + exit).
- **Mini Monitor Enhancements (`MiniMonitorViewModel.cs`, `MiniMonitorWindow.xaml`, `TelemetryModels.cs`):**
  - Added shared `PowerBreakdownExtensions.SummarizeDcComponents()` (`ComponentPowerSummary`) conserving `CpuWatts + GpuWatts + OtherDcWatts == PDcWatts`.
  - Exposed `CpuWattsText`, `GpuWattsText`, `MonthCostText`, `IsAlwaysOnTop` (`Topmost` TwoWay binding, default `true`), and `ToggleAlwaysOnTopCommand` in `MiniMonitorWindow` (`360×152`).
- **Dashboard KPI Completeness (`DashboardViewModel.cs`, `DashboardView.xaml`, `MonitoringHostedService.cs`):**
  - Added 8 Glass KPI cards/readouts on `DashboardView.xaml`: Month-end Forecast (`EnergyForecasterAndSimulator`), CPU Power, GPU Power, Other DC Components, Today's Peak Power (`TodayPeakWatts` with Vietnam midnight rollover), Today's Average Power (`TodayAvgWatts`), Service Uptime (`UptimeText`), and Active Tariff (`ActiveTariffTitleText` / `ActiveTariffVersionText`).
- **Automated Continuation Tests (`tests/WattScope.Tests/`):**
  - Expanded suite from `80` to **`89 / 89` passing tests** covering Pause/Resume/Shutdown IPC, WAL checkpointing, official tariff seed URLs, WPF decoupling reflection checks, `MiniMonitorViewModel`/`minimonitorwindow.baml`, `DashboardViewModel`/`dashboardview.baml`, `AppStateStore` tray tariff check, and `Strings.*.xaml` tray keys.

### Changed / Optimized
- **Official Tariff Reference URLs (`WattScopeConstants.cs`):** Prepended the 3 exact official URLs (`baochinhphu.vn` 1-11-2026 schedule, `evn.com.vn/vi-VN/news-l/Gia-dien-60-28`, `cskh.evnspc.vn/TraCuu/ThongTinGiaDien`) ahead of the 5 existing fallback URLs in `EvnReferenceSeeds.OfficialTariffUrls`.
- **WPF Decoupling from BackgroundService & Notifications:**
  - Moved `TrayIconBalloonSink` to `src/WattScope.UI/Services/TrayIconBalloonSink.cs` and removed `<UseWPF>true</UseWPF>` + `H.NotifyIcon.Wpf` from `WattScope.Notifications.csproj`.
  - Removed `<UseWPF>true</UseWPF>` from `WattScope.BackgroundService.csproj` and rewrote `SystemLifecycleMonitor.cs` using a native Win32 hidden top-level message window (`RegisterClassExW`, `CreateWindowExW`, `RegisterDeviceNotificationW`, `GetMessageW`, `WM_DEVICECHANGE`, `WM_POWERBROADCAST`, `WM_QUERYENDSESSION`, `WM_ENDSESSION`).
  - Verified zero `PresentationFramework`/`PresentationCore`/`WindowsBase`/`H.NotifyIcon` references in `WattScope.BackgroundService.deps.json` & `WattScope.Notifications.deps.json`.
  - Reduced `WattScope.BackgroundService.exe` steady-state Private Memory from **`86.91 MB avg / 87.89 MB max`** down to **`53.79–54.10 MB avg / 54.72–55.23 MB max`** (`-38%`, clearing the `< 60 MB` target) and reduced thread/handle counts (`39 -> 32–33` threads, `1,138 -> 851–868` handles).

---

## [1.0.0] - 2026-12-18

### Added
- **M1 (Foundation & Core Contracts):** 16-project `.NET 8.0 LTS` solution (`WattScope.sln`), frozen `WattScope.Core` models/interfaces/DTOs, `RESEARCH_REPORT.md`, `ARCHITECTURE.md`, `AGENTS.md`.
- **M2 (Pure Calculation Engines):** Trapezoidal & hardware-counter energy integrator (`WattScope.EnergyEngine`) with monotonic clock & gap isolation; overlap-deduplicated `PowerBreakdownEstimator` (`WattScope.PowerEstimator`) with 80 PLUS efficiency curves; Vietnamese `vi-VN` `VietnamBillingEngine` (`WattScope.BillingEngine`) supporting EVN Decision `2892/QĐ-BCT` 5-tier math, mid-cycle proration, household incremental billing, and 0 VNĐ drift daily reconciliation; multi-source fail-closed `EvnTariffUpdater` (`WattScope.TariffUpdater`); `CalibrationService` (`WattScope.Calibration`).
- **M3 (Persistence, Smart Meter, Analytics & Notifications):** SQLite WAL database (`WattScope.Database`) with `PRAGMA integrity_check`, SQLite Online Backup hot backup/restore, and FK-safe energy-preserving downsampling; `WattScope.SmartMeter` clients for MQTT (`MQTTnet` v4), Home Assistant, Shelly Gen1/2/3, ESPHome, TP-Link Tapo (KLAP), and USB HID UPS + `CrossSessionSecretStore`; `WattScope.Analytics` (`AppEnergyProfiler`, `PowerStateDetector`, `EnergyForecasterAndSimulator`, `SmartInsightsAdvisor`, CSV/JSON/XLSX/`PDFsharp` exports with `WindowsFontResolver`); `WattScope.Notifications` anti-spam alert engine.
- **M4 (Hardware Telemetry & Background Service):** Non-Admin `WindowsEnergyMeterProvider` (RAPL EMI / ACPI PMI), `NvmlGpuProvider` (with GTX 1050 Ti `NVML_ERROR_NOT_SUPPORTED` bounded model & TDR backoff), `AdlxGpuProvider`, `IntelGpuProvider`, `DdcCiMonitorProvider`, `LibreHardwareMonitorProvider` (passive D3 GPU & `IOCTL_STORAGE_CHECK_POWER_MODE` standby guards), `WmiInventoryProvider`, `CompositeHardwareProvider`, `TelemetryNormalizer`, `NamedPipeIpcServer` (`AuthenticatedUsers` ReadWrite + `NetworkSid` Deny), and `MonitoringHostedService`.
- **M5 (WPF Liquid Glass UI):** Dark/Light/System themes, dynamic `vi-VN`/`en-US` localization, 14 Sidebar pages, custom interactive `Canvas` charts, `MiniMonitorWindow`, and `H.NotifyIcon.Wpf` System Tray integration.
- **M6 (Automated Verification & Baseline):** 69 deterministic & integration tests (`AC-1`, `AC-2`, `AC-3`, IPC/ACL, DB rollup, UI STA/BAML) and initial performance baseline (`PERFORMANCE_BASELINE.md`, `TEST_REPORT.md`, `ACCURACY_REPORT.md`).
- **M7 (Optimization, Security Audit, Installer & Packaging):**
  - Added `WattScope.Installer` (`WattScopeSetup.exe` WPF + CLI installer/uninstaller with `--keep-data` / `--purge-data` + `WattScope.iss` Inno Setup template).
  - Added `scripts/build-release.ps1` and `scripts/package.ps1` producing `dist/WattScope.exe`, `dist/WattScope.BackgroundService.exe`, `dist/WattScopeSetup.exe`, and `dist/WattScope-Portable.zip`.
  - Added regression test for `DiagnosticsViewModel` offline integrity-check fallback plus 10 Gate 2 regression tests (`80 / 80` tests passing across `EnergyEngine`, `BillingEngine`, `PowerEstimator`, `DatabaseAndAnalytics`, `BackgroundServiceAndIpc`, `UiAndEndToEnd`).

### Changed / Fixed / Optimized
- **UI & Gate 2 Repairs:** Wrapped `_ipc.TriggerIntegrityCheckAsync()` in `try/catch` (`DiagnosticsViewModel.cs`), hardened cross-provider deduplication (`PowerEstimator`), Motherboard `k_vrm` / Cooling `fan_rpm` / `UserConfigured` Monitor overrides, SmartMeter offline restart delta persistence, `NamedPipeIpcServer` bounded framing-error drain guard before disconnect, and `ApplicationsViewModel` / `InsightsViewModel` UI bindings & localization.
- **Performance Optimizations:** Cached `GpuEngineCounterReader` adapter enumeration (30s) & utilization map (1.5s) across all GPU providers; skipped blocked Ring0 LHM CPU/Motherboard/PSU trees when non-Admin; cached `PhysicalDisk` `PerformanceCounter` handles & 5s DDC/CI monitor polls; throttled `Process.GetProcesses()` attribution to 3s; eliminated duplicate startup capability poll and embedded `ServiceStatusDto` inside `LiveSnapshotDto`.
- **Security Remediations:** Migrated `PdfSharpCore 1.3.67` -> `PDFsharp 6.2.4` (`MIT`) + `System.Security.Cryptography.Pkcs 10.0.16` (`MIT`) and pinned `SQLitePCLRaw.lib.e_sqlite3 2.1.14` (`Apache-2.0`), achieving **0 vulnerable transitive packages** across all 16 projects.
