# PROJECT_STATE.md — WattScope – PC Energy Monitor

**Updated:** 2026-12-18  
**Current Phase:** **M7 Continuation Round Complete — WPF-Free Service, Full Tray/Mini/Dashboard Feature Parity & Release Repackaged**  
**Repository Mode:** Local Git only (`git remote -v` empty; zero public pushes).

---

## 1. Milestone Status (`M1` – `M7` + Continuation)

| Milestone | Scope | Status | Verification Evidence |
|---|---|---|---|
| **M1** | Solution scaffold (16 `.csproj`), frozen `WattScope.Core`, `RESEARCH_REPORT.md`, `ARCHITECTURE.md`, `AGENTS.md` | **COMPLETED** | `dotnet build` clean; contracts frozen |
| **M2** | `EnergyEngine`, `PowerEstimator`, `BillingEngine`, `TariffUpdater`, `Calibration` + specs/guides | **COMPLETED** | AC-1 & AC-2 engines verified |
| **M3** | `Database`, `SmartMeter`, `Analytics`, `Notifications` + `SMART_METER_GUIDE.md` | **COMPLETED** | WAL DB, MQTT/HTTP/HID, XLSX/PDF verified |
| **M4** | `Hardware`, `Telemetry`, `BackgroundService` + `HARDWARE_COMPATIBILITY.md`, `SENSOR_CAPABILITY_MATRIX.md` | **COMPLETED** | Live telemetry verified on Win11 `Admin: False` |
| **M5** | `WattScope.UI` (14 pages, custom charts, Mini Monitor, Tray, Dark/Light, `vi-VN`/`en-US`) + `USER_GUIDE.md` | **COMPLETED** | BAML/STA ViewModel tests + live HWND verified |
| **M6** | `WattScope.Tests` (69 tests), `scripts/benchmark.ps1`, `PERFORMANCE_BASELINE.md`, `TEST_REPORT.md`, `ACCURACY_REPORT.md` | **COMPLETED** | `69 / 69` PASS; baseline measured |
| **M7** | Optimization Loop, Security/Vulnerability Audit, `WattScope.Installer`, `scripts/build-release.ps1` & `package.ps1`, `dist/` smoke tests, Gate 2 regression & Pipe drain fix, 27 docs | **COMPLETED** | `80 / 80` PASS; **0** vulnerable NuGet packages |
| **M7 Cont.** | Full System Tray menu (`Pause`/`Resume`/`Today`/`Tariff`/`StopService` + WAL checkpoint), Mini Monitor (`CPU`/`GPU`/`Month`/`AlwaysOnTop`), 8 Dashboard KPIs, official EVN/ChinhPhu/EVNSPC URLs, Win32 WPF decoupling of `BackgroundService` & `Notifications`, repackaged `dist/` | **COMPLETED** | **`89 / 89` PASS**; `0` WPF refs in Service/Notifications; Service Private Memory **`53.79–54.10 MB`** (`< 60 MB` target met); all 4 `dist/` artifacts smoke-tested |

---

## 2. Live Host & Build Snapshot

- **Build (`Release`):** `0 Warnings, 0 Errors` (`dotnet build WattScope.sln -c Release`)
- **Automated Tests:** **`89 / 89 Passed`** (`EnergyEngineTests` 13, `BillingEngineTests` 21, `PowerEstimatorAndScenarioTests` 26, `DatabaseAndAnalyticsTests` 8, `BackgroundServiceAndIpcTests` 11, `UiAndEndToEndTests` 10)
- **WPF Decoupling Status:**
  - `WattScope.BackgroundService.csproj` and `WattScope.Notifications.csproj` have `<UseWPF>true</UseWPF>` and `H.NotifyIcon.Wpf` completely removed; `SystemLifecycleMonitor.cs` uses a pure native Win32 hidden top-level message window (`RegisterClassExW` / `CreateWindowExW` / `RegisterDeviceNotificationW`).
  - `WattScope.BackgroundService.deps.json`, `WattScope.Notifications.deps.json`, and `dist/app/WattScope.BackgroundService.deps.json` contain **0** WPF/`H.NotifyIcon` references.
- **Post-WPF-Decoupling Benchmark (`scripts/benchmark.ps1 -DurationSeconds 15 -Configuration Release`):**
  - `WattScope.BackgroundService.exe`: Warm Startup `2,592.9 ms` (cold Run 1 `7,527.8 ms`), CPU avg `0.513–0.527%`, Private Memory **`53.79–54.10 MB` avg / `54.72–55.23 MB` max** (down from `86.91 / 87.89 MB`, **`< 60 MB` target achieved**), Working Set `120.50–120.73 MB` (down from `150.41 MB`), Threads `32–33` (down from `39`), Handles `851–868` (down from `1,138`).
  - `WattScope.exe`: Startup `987.7–1,069.2 ms`, CPU avg `0.480–0.486%`, Private Memory **`98.94–100.09 MB` avg / `100.82–101.35 MB` max** (`< 150 MB` target met).
- **Packaged Deliverables (`dist/`):**
  - `dist/WattScope.exe` (`18.60 MB` / `19,499,028` bytes, SHA-256 `785F8D47639752A469F7CFDF7FD48EAB6EA4FF0EC04D5D3519F5287A14801315`)
  - `dist/WattScope.BackgroundService.exe` (`23.24 MB` / `24,373,122` bytes, SHA-256 `C50B31E86207C7CE99B04741437B2C19BA387A6C1CFDF6B84B8A3013B7AAF7D5`)
  - `dist/WattScopeSetup.exe` (`9.96 MB` / `10,448,451` bytes, SHA-256 `8EB368A5FC1EE2484255E6AB3ACF0CBC649C44FEB37F93540A120F80A2C85FDB`, `--install`, `--uninstall --keep-data`, `--uninstall --purge-data` verified)
  - `dist/WattScope-Portable.zip` (`9.63 MB` / `10,095,314` bytes, SHA-256 `BBE4A64CFB81479D1E14D427E25B868766BA3753269948CC2E0744728D6231F7`, `portable.flag`, `./data/wattscope.db`, `clean_shutdown.marker`, `Pause`/`Resume`/`ShutdownService` IPC verified)
