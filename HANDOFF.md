# WattScope – PC Energy Monitor: Engineering Handoff (`HANDOFF.md`)

**Handoff Date:** 2026-12-18  
**Version:** `1.0.1` (Milestones `M1`–`M7` + Continuation Round Complete)  
**Repository:** Local Git workspace (`c:\Users\anhan\Downloads\New folder\WattScope\`) — zero remote configured (`git remote -v` empty; no public push performed).

---

## 1. Architecture Summary (Post-Continuation)

- **`WattScope.BackgroundService` (WPF-Free Worker / Windows Service):**
  - Pure `net8.0-windows` worker without `UseWPF` or `H.NotifyIcon.Wpf`.
  - Uses a native Win32 hidden top-level message window (`SystemLifecycleMonitor.cs`: `RegisterClassExW`, `CreateWindowExW`, `RegisterDeviceNotificationW`, `GetMessageW`) for USB/Monitor PnP device events (`WM_DEVICECHANGE`), sleep/wake (`WM_POWERBROADCAST`), and OS shutdown (`WM_QUERYENDSESSION`/`WM_ENDSESSION`).
  - Serves Named Pipe IPC (`WattScope.Telemetry.v1`) including `PauseMonitoring`, `ResumeMonitoring` (recording `EnergyGapReason.MonitoringPaused` without extrapolation), and `ShutdownService` (clean flush, SQLite `PRAGMA wal_checkpoint(TRUNCATE)`, `clean_shutdown.marker`, and graceful host termination).
  - Steady-state footprint: **`53.79–54.10 MB` avg Private Memory** (`54.72–55.23 MB` max, `< 60 MB` target achieved).
- **`WattScope.Notifications` (WPF-Free Alert Engine):**
  - Pure `net8.0-windows` alert router with anti-spam cooldowns and manual `NotifyTariffCheckResultAsync` dispatch; `TrayIconBalloonSink` resides cleanly in `WattScope.UI.Services`.
- **`WattScope.UI` (WPF Liquid Glass Client):**
  - Full System Tray menu (`Show/Hide`, `View Today's Stats`, `Toggle Mini Monitor`, `Sampling Profile`, `Pause/Resume Monitoring`, `Check Electricity Tariff`, `Stop Monitoring Service`, `Exit`).
  - `MiniMonitorWindow` (`360×152`) displaying `Total`, `PC AC`, `CPU`, `GPU`, `Today kWh/Cost`, `Month Cost`, `Active Tier`, `Always on Top` (`Topmost` TwoWay toggle), `Lock`, `Expand`, `Hide`, and `Opacity`.
  - `DashboardView` surfacing all 6 top power/energy cards plus 8 detailed KPIs (`Month-end Forecast`, `CPU Power`, `GPU Power`, `Other DC Components`, `Peak Power`, `Average Power`, `Service Uptime`, `Active Tariff` title/version).

---

## 2. Quick Start for Maintainers

### Build & Test
```powershell
dotnet restore "c:\Users\anhan\Downloads\New folder\WattScope\WattScope.sln"
dotnet build "c:\Users\anhan\Downloads\New folder\WattScope\WattScope.sln" -c Release --no-restore
dotnet test "c:\Users\anhan\Downloads\New folder\WattScope\WattScope.sln" -c Release --no-build --logger "trx;LogFileName=test-results.trx"
```

### Verify Zero WPF Dependencies in Service & Notifications
```powershell
Select-String -Path "c:\Users\anhan\Downloads\New folder\WattScope\src\WattScope.BackgroundService\bin\Release\net8.0-windows\WattScope.BackgroundService.deps.json" -Pattern "PresentationFramework|PresentationCore|WindowsBase|H\.NotifyIcon"
Select-String -Path "c:\Users\anhan\Downloads\New folder\WattScope\src\WattScope.Notifications\bin\Release\net8.0-windows\WattScope.Notifications.deps.json" -Pattern "PresentationFramework|PresentationCore|WindowsBase|H\.NotifyIcon"
```

### Release Packaging & Benchmarking
```powershell
powershell -ExecutionPolicy Bypass -File "c:\Users\anhan\Downloads\New folder\WattScope\scripts\package.ps1" -Configuration Release
powershell -ExecutionPolicy Bypass -File "c:\Users\anhan\Downloads\New folder\WattScope\scripts\benchmark.ps1" -DurationSeconds 15 -Configuration Release
```

---

## 3. Verification & Smoke-Test Status at Handoff

- **Build:** `0 Warnings, 0 Errors` across all 16 projects (`net8.0` / `net8.0-windows`).
- **Tests:** **`89 / 89`** automated tests passing (`EnergyEngineTests` 13, `BillingEngineTests` 21, `PowerEstimatorAndScenarioTests` 26, `DatabaseAndAnalyticsTests` 8, `BackgroundServiceAndIpcTests` 11, `UiAndEndToEndTests` 10).
- **Live Smoke Tests Completed on Rebuilt `dist/` Artifacts:**
  1. `dist/WattScope.BackgroundService.exe` (`23.24 MB`, SHA-256 `C50B31E86207C7CE99B04741437B2C19BA387A6C1CFDF6B84B8A3013B7AAF7D5`) + `dist/WattScope.exe` (`18.60 MB`, SHA-256 `785F8D47639752A469F7CFDF7FD48EAB6EA4FF0EC04D5D3519F5287A14801315`): live Named Pipe snapshot (`32,857` bytes), UI HWND initialization (`UiHwndReady=True`), and clean `ShutdownService` exit verified.
  2. `dist/WattScope-Portable.zip` (`9.63 MB`, SHA-256 `BBE4A64CFB81479D1E14D427E25B868766BA3753269948CC2E0744728D6231F7`): extracted to isolated temp dir, `portable.flag` detected, `./data/wattscope.db` & `clean_shutdown.marker` created, `GetLiveSnapshot` (`32,870` bytes), `PauseMonitoring`, `ResumeMonitoring`, and `ShutdownService` verified.
  3. `dist/WattScopeSetup.exe` (`9.96 MB`, SHA-256 `8EB368A5FC1EE2484255E6AB3ACF0CBC649C44FEB37F93540A120F80A2C85FDB`): unattended `--install` (`ExitCode=0`), `--uninstall --keep-data` (verified `wattscope.db` preserved & Uninstall registry removed), and `--uninstall --purge-data` (verified full directory purge).
  4. **Process Hygiene:** `0` leftover `WattScope*` processes after all runs.

---

## 4. Recommended Next Steps on Physical Test Bench (Admin + External Hardware)
1. **Live External Meter Calibration:** Connect a physical wattmeter / Shelly / Tapo / Home Assistant smart plug (`docs/guides/SMART_METER_GUIDE.md`) and run Hybrid Calibration to benchmark real `P_PC_AC` vs wall-outlet error (`ACCURACY_REPORT.md`).
2. **Elevated Windows Service + Soak Test:** Run `WattScopeSetup.exe` as Administrator with `--service` to verify Session 0 `WattScopeService`, LHM Ring0 SuperIO/MSR sensors, physical S3 sleep/resume (`WM_POWERBROADCAST`), and 8h/24h memory stability.
3. **Live EVN Web Tariff Verification:** Trigger Tray -> "Check Electricity Tariff" on a machine with live access to `baochinhphu.vn` / `evn.com.vn` / `cskh.evnspc.vn` to verify live HTML structure against `TariffHtmlParser.cs`.
