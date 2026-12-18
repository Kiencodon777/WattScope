# WattScope – PC Energy Monitor: Test Report (`TEST_REPORT.md`)

**Report Date:** 2026-12-18  
**Milestone:** M7 Continuation Round (Tray Menu, Mini Monitor, Dashboard KPIs, Official Tariff URLs, WPF-Free Service & Notifications)  
**Solution Build:** `dotnet build "c:\Users\anhan\Downloads\New folder\WattScope\WattScope.sln" -c Release` — **0 Warnings, 0 Errors**  
**Automated Test Run:** `dotnet test "c:\Users\anhan\Downloads\New folder\WattScope\WattScope.sln" -c Release --no-build --logger "trx;LogFileName=test-results.trx"`  
**Result Summary:** **89 / 89 Automated Tests PASSED** (`0 Failed`, `0 Skipped`, Duration `4 s`, TRX: `tests/WattScope.Tests/TestResults/test-results.trx`).

---

## 1. Automated Acceptance & Integration Test Matrix

| Suite File | Acceptance Criteria | Test Cases Executed | Outcome |
|---|---|---|---|
| `EnergyEngineTests.cs` | **AC-1** | Constant power (`100W×10h=1kWh`, `200W×5h=1kWh`, `500W×2h=1kWh`, `1000W×1h=1kWh`, `300W×8h=2.4kWh`), variable linear ramp + irregular intervals (`0.5s`, `1.2s`, `3.7s`, `5.0s`, `3.6s`), `Suspend`/`Resume` & `ReconcileStartupGap` sleep/crash/shutdown isolation (zero extrapolation, zero `0 W` injection), hardware counter delta, 32-bit wrap-around, `curr < prev` reset guard, monotonic clock immunity to wall-clock/DST/leap-year jumps, `IntegratePcAcOnly` | **13 / 13 PASS** |
| `BillingEngineTests.cs` | **AC-2** | Fixed rate `3,000 đ/kWh` (`1`, `10`, `100 kWh`, with & without 8% VAT), EVN Decision `2892/QĐ-BCT` checkpoints (`0`, `100 -> 190,100`, `200 -> 419,000`, `400 -> 997,800`, `700 -> 2,034,600`), boundary/top-tier values (`99.99`, `100.01`, `700.5`, `1000`), `MidpointRounding.AwayFromZero`, mid-cycle tariff/VAT/tier-count change with prorated widths & `BaseEnergy` split (proportional + exact readings), non-calendar leap-year cycle (`2024-02-15 -> 2024-03-14`), `HouseholdIncremental`, Largest Remainder daily reconciliation (`0 VNĐ` drift) | **21 / 21 PASS** |
| `PowerEstimatorAndScenarioTests.cs` | **AC-3** | Test-only `SimulatedSensorProvider` scenarios: no-dGPU iGPU dedup, multi-GPU (D3 `Sleeping` stays asleep + active GPU), Intel/AMD CPU overlap dedup (`PKG` vs `PP0`/`PP1`/included `CpuDram`), cross-provider deduplication (`WindowsEnergyMeter` vs `LibreHardwareMonitor` CPU PKG, `NvmlGpuProvider` vs `LibreHardwareMonitor` GPU board, `LibreHardwareMonitor` vs `WmiInventoryProvider` sleeping storage), missing CPU/GPU sensors, faulted (`NaN`, `Infinity`, `-5 W`, `15000 W`) & stale sensors, non-Admin fallback & fault isolation (`CompositeHardwareProvider`), GPU TDR recovery (`TopologyAndFaultTracker`), scope overlap (`GpuBoard` vs sub-sensors; `WholeSetupAc` in `HardwareMeasurement` mode), Motherboard `k_vrm` estimation on `WmiInventoryProvider`-shaped samples, Cooling `fan_rpm` scaling & DDC/CI monitor `UserConfigured` calibration override, Smart Meter `VA`/`W`/`PF` & offline reset, all 80 PLUS PSU curve tiers, `HybridCalibration` convergence (`<= 1%` error against measured AC) | **26 / 26 PASS** |
| `DatabaseAndAnalyticsTests.cs` | R3 / R4 / Continuation | SQLite WAL concurrency, `PRAGMA integrity_check`, `BackupDatabaseAsync` hot backup / `RestoreDatabaseAsync` (including corrupt file rejection), FK-safe retention & downsampling (`SUM(energy_wh)` & `SUM(cost_vnd)` conservation), `SqliteTelemetryDatabase.CheckpointWalAsync` (`PRAGMA wal_checkpoint(TRUNCATE)`), `EvnReferenceSeeds.OfficialTariffUrls` exact leading 3 official EVN/ChinhPhu/EVNSPC URLs & `EvnTariffUpdater` allow-list validation, `TariffScheduleValidator` & `TariffHtmlParser` fail-closed payload rejection, `AppEnergyProfiler` conservation invariant, `ReportExporter` (CSV UTF-8 BOM, JSON, XLSX, PDF with Vietnamese `VNĐ` / `đ` glyphs via `PDFsharp 6.2.4`), `NotificationService` anti-spam cooldowns | **8 / 8 PASS** |
| `BackgroundServiceAndIpcTests.cs` | R4 / IPC / Security / WPF Decoupling | `PipeSecurity` ACL verification (`LocalSystemSid`, `BuiltinAdministratorsSid`, `AuthenticatedUserSid` Allow `ReadWrite`; `NetworkSid` Deny), `SingleInstanceMutexGuard` cross-thread exclusion, `CrossSessionSecretStore` UserMode + ServiceMode DPAPI roundtrip & cleanup, end-to-end `MonitoringHostedService` + `NamedPipeIpcServer` + `NamedPipeIpcClient` roundtrip (`GetServiceStatus`, `GetLiveSnapshot`, `GetCapabilityMatrix`, `GetBillingSummary`, `TriggerIntegrityCheck`, `SetSamplingProfile`, `ExportBackup`), SmartMeter `SyncOfflineEnergy` delta persistence (`TodayEnergyKwh` + SQLite), oversized length-prefixed IPC frame disconnect & recovery, `PauseMonitoring` -> `ResumeMonitoring` (suspends sampling, records `EnergyGapReason.MonitoringPaused`, zero extrapolation), `PauseMonitoring` -> `SetSamplingProfile` preserves paused state, `PauseMonitoring` -> `ShutdownService` without resume (records gap, flushes batches, checkpoints SQLite WAL, writes `clean_shutdown.marker`, stops host), `SystemLifecycleMonitor` start/dispose lifecycle & reflection check confirming `WattScope.BackgroundService` and `WattScope.Notifications` carry zero WPF/`H.NotifyIcon.Wpf` references | **11 / 11 PASS** |
| `UiAndEndToEndTests.cs` | M5 / UI / IPC / Continuation | `WattScope.UI.Services.IpcPipeClient` length-prefixed JSON roundtrip (`GetServiceStatus`, `PauseMonitoringAsync`, `ResumeMonitoringAsync`, `ShutdownServiceAsync`), compiled BAML `ResourceDictionary` loading (`Strings.vi-VN`, `Strings.en-US`, `Dark.xaml`, `Light.xaml`) + `LocalizationService` / `ThemeService` transitions & all 5 `Tray.*` keys, STA ViewModel instantiation & command execution (`DashboardViewModel`, `BillingViewModel`, `DiagnosticsViewModel` offline-pipe direct DB fallback, `TariffManagerViewModel`), `BoolInvertConverter` & compiled `TariffManagerView.baml` / `App.baml` binding verification, `InsightsViewModel` + `SmartInsightsAdvisor` key localization in `vi-VN` & `en-US`, `ApplicationsViewModel` Live & Historical GPU%/conservation checks, `MiniMonitorViewModel` + `minimonitorwindow.baml` (`CpuWattsText`, `GpuWattsText`, `MonthCostText`, `IsAlwaysOnTop`, `ToggleAlwaysOnTopCommand`), `DashboardViewModel` + `dashboardview.baml` (all 8 new KPIs + `Cpu + Gpu + OtherDc == PDcWatts` conservation), `AppStateStore` manual tray tariff check notification | **10 / 10 PASS** |

---

## 2. WPF Decoupling & `deps.json` Verification

- **Build & Publish Dependency Audit:**
  - `src/WattScope.BackgroundService/bin/Release/net8.0-windows/WattScope.BackgroundService.deps.json`: **0 matches** for `PresentationFramework|PresentationCore|WindowsBase|H\.NotifyIcon`.
  - `src/WattScope.Notifications/bin/Release/net8.0-windows/WattScope.Notifications.deps.json`: **0 matches** for `PresentationFramework|PresentationCore|WindowsBase|H\.NotifyIcon`.
  - `dist/app/WattScope.BackgroundService.deps.json`: **0 matches** for `PresentationFramework|PresentationCore|WindowsBase|H\.NotifyIcon`.
- **Assembly Reflection Audit (`SystemLifecycleMonitor_StartsAndDisposesWithoutWpf_AndServiceAndNotificationsHaveNoWpfReferences`):**
  - Verified `WattScope.BackgroundService.Assembly.GetReferencedAssemblies()` and `WattScope.Notifications.Assembly.GetReferencedAssemblies()` do not reference `PresentationFramework`, `PresentationCore`, `WindowsBase`, or `H.NotifyIcon.Wpf`.

---

## 3. Live Reference Machine & `dist/` Smoke Verification (`Admin: False`)

Executed live via `scripts/benchmark.ps1` and isolated temp-dir smoke checks on:
- **OS:** Windows 11 Pro Build `26200` (64-bit, 12 logical cores)
- **CPU:** 11th Gen Intel Core i5-11400F -> `WindowsEnergyMeter` (`RAPL_Package0_PKG`) reported `19.09–20.76 W` (`HardwareReported`) without Admin; `PP0`/`PP1` & LHM zero/admin sensors deduplicated or marked `RequiresAdmin`/`Unsupported` (**PASS**).
- **GPU:** NVIDIA GeForce GTX 1050 Ti -> `nvmlDeviceGetPowerUsage` unsupported (`NVML_ERROR_NOT_SUPPORTED`) -> bounded `Estimated` (`29.25–29.68 W`, capped by `75.0 W` enforced limit) (**PASS**).
- **Monitor:** `MSI MP223` -> DDC/CI brightness `100%` -> `38.00 W` (`Estimated`) (**PASS**).
- **Inventory & Storage:** `2x DDR4-3200`, `PRIME H510M-K R2.0`, 3 drives (`WDC WD800JD-75MSA3`, `ST3500312CS`, `TEAM T253LE240G`), 3 USB/HID endpoints (**PASS**).

### Rebuilt `dist/` Artifacts & Live Smoke Results

| Deliverable | Size | SHA-256 | Smoke Test Verification | Outcome |
|---|---|---|---|---|
| `dist/WattScope.BackgroundService.exe` | `24,373,122` bytes (`23.24 MB`) | `C50B31E86207C7CE99B04741437B2C19BA387A6C1CFDF6B84B8A3013B7AAF7D5` | Launched `--user-mode --data-dir <temp>`; returned `32,857`-byte `GetLiveSnapshot` JSON over Named Pipe; cleanly exited on `ShutdownService` IPC (`ServiceShutdownClean=True`) | **PASS** |
| `dist/WattScope.exe` | `19,499,028` bytes (`18.60 MB`) | `785F8D47639752A469F7CFDF7FD48EAB6EA4FF0EC04D5D3519F5287A14801315` | Launched against single-file service; WPF main window HWND initialized (`UiHwndReady=True`) and benchmarked at `987.7–1,069.2 ms` startup, `98.94–100.09 MB` avg Private Memory | **PASS** |
| `dist/WattScope-Portable.zip` | `10,095,314` bytes (`9.63 MB`) | `BBE4A64CFB81479D1E14D427E25B868766BA3753269948CC2E0744728D6231F7` | Extracted to isolated temp dir; `portable.flag` present; `GetLiveSnapshot` (`32,870` bytes), `PauseMonitoring` (`isMonitoringPaused=true`), `ResumeMonitoring` (`isMonitoringPaused=false`), and `ShutdownService` (`ExitedClean=True`) verified; `./data/wattscope.db` and `./data/clean_shutdown.marker` written | **PASS** |
| `dist/WattScopeSetup.exe` | `10,448,451` bytes (`9.96 MB`) | `8EB368A5FC1EE2484255E6AB3ACF0CBC649C44FEB37F93540A120F80A2C85FDB` | CLI `--install --dir <temp> --portable --no-startmenu` (`ExitCode=0`, created `WattScope.exe`, `WattScopeUninstall.exe`, HKCU Uninstall entry); `--uninstall --keep-data` (`ExitCode=0`, preserved `data/wattscope.db`, removed binaries & registry entry); `--uninstall --purge-data` (`ExitCode=0`, purged install & data dir completely) | **PASS** |

*Post-smoke check: `Get-Process -Name "WattScope*"` confirmed **0** leftover running processes.*

---

## 4. Items Explicitly Marked `NOT VERIFIED`

In accordance with strict verification honesty (`ORIGINAL_REQUEST.md` & `SPEC.md`), the following items **cannot** be directly verified in this environment and are explicitly recorded as `NOT VERIFIED`:

| Item | Status | Exact Reason |
|---|---|---|
| Physical Wall-Outlet Power Accuracy vs External Hardware Wattmeter (e.g., Kill-A-Watt / calibrated power analyzer) | **NOT VERIFIED** | No physical external AC power meter or live smart plug device is connected to this test workstation. Software estimation and PSU curve math are verified against analytical specifications and deterministic simulated inputs only. |
| Multi-Hour Long-Duration Soak Stability Tests (1h / 8h / 24h continuous run) | **NOT VERIFIED** | Execution window for automated build/test/benchmark runs is bounded (~minutes); 1h/8h/24h memory leak & drift soak runs were not executed. |
| Live Real-World Sleep / Hibernate Power Transition on Physical Host | **NOT VERIFIED** | Putting the host OS into physical S3/Modern Standby sleep would suspend the test session; Win32 `WM_POWERBROADCAST` parsing and `OnPowerTransition` gap isolation are verified via unit/integration tests. |
| Live Windows Service (`LocalSystem` Session 0) SCM Installation & Reboot Auto-Start | **NOT VERIFIED** | Current shell runs unprivileged (`Admin: False`), preventing `sc.exe create` / Session 0 service registration; ServiceMode pipe ACLs & user-mode host lifecycle were verified directly. |
| Live EVN / MOIT / ChinhPhu Web Tariff Scraping Against External Internet Endpoints | **NOT VERIFIED** (Seed Pending Live Check) | Automated tests verify `TariffHtmlParser`, `OfficialTariffUrls`, & `EvnTariffUpdater` deterministically via mocked HTTP handlers; live external HTML structure on `baochinhphu.vn` / `evn.com.vn` / `cskh.evnspc.vn` can vary and remains flagged as `EmbeddedReferenceSeed (VerifiedFromOfficialWeb=false)`. |
| AMD ADLX (`amdadlx64.dll`), Intel Arc IGCL (`ControlLib.dll`), & Live MQTT/Shelly/Tapo/HID UPS Devices | **NOT VERIFIED** | Reference workstation has Intel i5-11400F + NVIDIA GTX 1050 Ti with no AMD/Intel Arc GPU or physical smart meter/UPS hardware attached. |
