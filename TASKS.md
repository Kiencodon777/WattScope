# TASKS.md — WattScope – PC Energy Monitor Task Ledger

## Milestone Checklist

- [x] **M1 — Foundation & Core Contracts:** `WattScope.sln`, `Directory.Build.props`, `.gitignore`, 16 `.csproj` files, `WattScope.Core`, `RESEARCH_REPORT.md`, `ARCHITECTURE.md`, `AGENTS.md`, initial `DEPENDENCIES_AND_LICENSES.md`.
- [x] **M2 — Pure Calculation Engines:** `WattScope.EnergyEngine`, `WattScope.PowerEstimator`, `WattScope.BillingEngine`, `WattScope.TariffUpdater`, `WattScope.Calibration`, `ENERGY_MODEL.md`, `BILLING_SPECIFICATION.md`, `TARIFF_SOURCES.md`, `EVN_TARIFF_GUIDE.md`, `PSU_CALIBRATION_GUIDE.md`.
- [x] **M3 — Persistence, Smart Meter, Analytics & Notifications:** `WattScope.Database`, `WattScope.SmartMeter`, `WattScope.Analytics`, `WattScope.Notifications`, `SMART_METER_GUIDE.md`.
- [x] **M4 — Hardware Telemetry & Background Service:** `WattScope.Hardware`, `WattScope.Telemetry`, `WattScope.BackgroundService`, `HARDWARE_COMPATIBILITY.md`, `SENSOR_CAPABILITY_MATRIX.md`, `SENSOR_TROUBLESHOOTING_GUIDE.md`.
- [x] **M5 — WPF Liquid Glass UI:** `WattScope.UI` (14 pages, Mini Monitor, System Tray, Dark/Light, `vi-VN`/`en-US`), `USER_GUIDE.md`.
- [x] **M6 — Automated Testing & Baseline:** `WattScope.Tests` (69/69), `scripts/benchmark.ps1`, `PERFORMANCE_BASELINE.md`, `TEST_REPORT.md`, `ACCURACY_REPORT.md`.
- [x] **M7 — Optimization Loop, Security Audit, Installer, Packaging & Final Docs:**
  - [x] Fix `DiagnosticsViewModel` offline integrity check fallback + add regression test; resolve all Gate 2 repair waves + Named Pipe framing-error drain race (**80 / 80** tests PASS).
  - [x] Optimize hardware counter caching, LHM non-Admin subtree skipping, 3s process profiling, startup poll deduplication, and embedded `ServiceStatusDto`.
  - [x] Remediate transitive NuGet CVEs (`SQLitePCLRaw.lib.e_sqlite3 2.1.14`, `PDFsharp 6.2.4` + `System.Security.Cryptography.Pkcs 10.0.16`) -> **0** vulnerable packages.
  - [x] Implement `WattScope.Installer` (`WattScopeSetup.exe` WPF + CLI + `WattScope.iss`).
  - [x] Implement `scripts/build-release.ps1` and `scripts/package.ps1` and build `dist/`.
  - [x] Live smoke-test direct EXEs, `WattScope-Portable.zip`, and `WattScopeSetup.exe` (`--install`, `--uninstall --keep-data`, `--uninstall --purge-data`).
  - [x] Complete `PERFORMANCE_REPORT.md`, `SECURITY_REPORT.md`, `KNOWN_LIMITATIONS.md`, `CHANGELOG.md`, `RELEASE_NOTES.md`, `HANDOFF.md`, `README.md`, `PROJECT_STATE.md`, `TASKS.md`, `INSTALL_GUIDE.md`, and finalized `DEPENDENCIES_AND_LICENSES.md`.

## Remaining `NOT VERIFIED` External Hardware / Long-Soak Items
- [ ] Physical wall-outlet wattmeter comparison (`NOT VERIFIED` — no physical wattmeter connected).
- [ ] 1h / 8h / 24h soak stability test (`NOT VERIFIED` — outside bounded run window).
- [ ] Physical S3/Modern Standby sleep & Windows Service Session 0 reboot persistence (`NOT VERIFIED` — host unprivileged `Admin: False`).
- [ ] Live EVN / MOIT / ChinhPhu web tariff verification (`NOT VERIFIED` — reference seed active).
- [ ] Physical AMD ADLX, Intel Arc IGCL, and MQTT/Shelly/Tapo/HID UPS hardware tests (`NOT VERIFIED`).
