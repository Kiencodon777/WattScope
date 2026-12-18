# WattScope – PC Energy Monitor

**WattScope** is a native Windows 10/11 64-bit (`.NET 8.0 LTS`) real-time PC power telemetry, energy integration (`kWh`), Vietnamese EVN electricity billing (`VNĐ`), and cost forecasting application built with C# 12, WPF MVVM, SQLite (WAL), and a decoupled Windows Background Service (`Named Pipes` IPC).

---

## Key Capabilities

- **Non-Admin & Elevated Hardware Telemetry (`WattScope.Hardware`, `WattScope.Telemetry`):**
  - Reads Windows `Energy Meter` (Intel/AMD RAPL EMI) and `Power Meter` (ACPI PMI) without Administrator privileges or disabling Secure Boot / HVCI.
  - Runtime-probed NVIDIA NVML (`nvml.dll`, including bounded utilization/clock estimation on shuntless GPUs such as GTX 1050 Ti), AMD ADLX/ADL2, Intel IGCL, DDC/CI monitor brightness (`dxva2.dll`), WMI inventory, and unmodified `LibreHardwareMonitorLib 0.9.6` (`MPL-2.0`).
  - Passive `SetupAPI` D3 GPU and `IOCTL_STORAGE_CHECK_POWER_MODE` storage standby checks prevent waking sleeping GPUs or spinning up idle HDDs.
  - Strict overlap deduplication (`PKG` vs `PP0`/`PP1`, `GpuBoard` vs sub-domains, external smart meter vs internal `P_PC_AC`) and explicit `MeasurementType` + `ConfidenceInfo` metadata on every reading.
- **Real-Time Energy & Vietnamese EVN Billing (`WattScope.EnergyEngine`, `WattScope.BillingEngine`, `WattScope.TariffUpdater`):**
  - Monotonic-clock trapezoidal `kWh` integration with Sleep/Hibernate/Crash gap isolation and hardware counter wrap/reset handling.
  - Full `vi-VN` (`Asia/Ho_Chi_Minh`) billing math supporting fixed rate, average reference rate, EVN 5-tier progressive schedules (reference seed `EVN-2892-QD-BCT-2026-11-01`), mid-cycle tariff/VAT changes, household incremental cost, and 0 VNĐ drift daily reconciliation.
  - Fail-closed HTTPS multi-source tariff updater (`evn.com.vn`, `cskh.evnspc.vn`, `moit.gov.vn`, `chinhphu.vn`, `baochinhphu.vn`) with offline fallback.
- **Local-First SQLite Persistence, Smart Meters & Exports (`WattScope.Database`, `WattScope.SmartMeter`, `WattScope.Analytics`):**
  - SQLite WAL mode with `PRAGMA integrity_check`, SQLite Online Backup hot backups, and FK-safe energy-preserving downsampling.
  - Integrations for MQTT (`MQTTnet` v4), Home Assistant, Shelly Gen1/2/3, ESPHome, TP-Link Tapo, and USB HID UPS, secured via Windows Credential Manager / cross-session DPAPI.
  - Per-application energy attribution (CPU/GPU/Disk/Memory only — zero window-title/keystroke collection) and exports to CSV (UTF-8 BOM), JSON, Excel (`.xlsx`), and Vietnamese PDF (`PDFsharp 6.2.4`).
- **Liquid Glass / Fluent WPF UI (`WattScope.UI`):**
  - 14 navigation pages, custom interactive `Canvas` charts, Dark/Light/System themes, `vi-VN` / `en-US` localization, `MiniMonitorWindow`, and System Tray support.

---

## Solution Architecture (16 Projects)

- `src/WattScope.Core` — Frozen domain models, enums, interfaces, IPC DTOs, localization catalog (`net8.0`)
- `src/WattScope.Hardware` — Hardware sensor providers & passive power-state probes (`net8.0-windows`)
- `src/WattScope.Telemetry` — Normalization, anomaly/stale guards, topology tracking (`net8.0`)
- `src/WattScope.PowerEstimator` — Overlap deduplication, component models, 80 PLUS PSU curve (`net8.0`)
- `src/WattScope.EnergyEngine` — Trapezoidal/counter `kWh` integration & gap reconciliation (`net8.0`)
- `src/WattScope.BillingEngine` — EVN progressive, fixed, mid-cycle, household incremental math (`net8.0`)
- `src/WattScope.TariffUpdater` — HTTPS tariff parser, validator & offline cache (`net8.0`)
- `src/WattScope.Database` — SQLite WAL persistence, migrations, rollup & Online Backup (`net8.0`)
- `src/WattScope.SmartMeter` — MQTT/HA/Shelly/ESPHome/Tapo/HID UPS & secret store (`net8.0-windows`)
- `src/WattScope.Analytics` — App Energy Profiler, Power State, Forecaster/Simulator, Exporters (`net8.0`)
- `src/WattScope.Calibration` — Hybrid profile & PSU efficiency curve calibration (`net8.0`)
- `src/WattScope.Notifications` — Anti-spam alert engine & tray/toast sinks (`net8.0-windows`)
- `src/WattScope.BackgroundService` — Windows Service / User-Mode collector & Named Pipe server (`net8.0-windows`)
- `src/WattScope.UI` — WPF Liquid Glass desktop app (`WattScope.exe`, `net8.0-windows`)
- `src/WattScope.Installer` — Standalone WPF + CLI Setup & Uninstaller (`WattScopeSetup.exe`, `net8.0-windows`)
- `tests/WattScope.Tests` — Automated xUnit verification suite (`80 / 80` passing)

---

## Build, Test & Packaging Commands

```powershell
# Build & Test
dotnet build WattScope.sln -c Release
dotnet test WattScope.sln -c Release --no-build

# Security & Vulnerability Audit
dotnet list WattScope.sln package --vulnerable --include-transitive

# Build Release Executables, Portable ZIP & Installer into dist\
powershell -ExecutionPolicy Bypass -File .\scripts\package.ps1

# Live Machine Performance Benchmark
powershell -ExecutionPolicy Bypass -File .\scripts\benchmark.ps1 -DurationSeconds 10 -Configuration Release
```

---

## Documentation Index

- **Architecture & Engineering:** `AGENTS.md`, `ARCHITECTURE.md`, `RESEARCH_REPORT.md`, `PROJECT_STATE.md`, `TASKS.md`
- **Hardware & Modeling:** `HARDWARE_COMPATIBILITY.md`, `SENSOR_CAPABILITY_MATRIX.md`, `ENERGY_MODEL.md`, `BILLING_SPECIFICATION.md`, `TARIFF_SOURCES.md`
- **Verification & Releases:** `TEST_REPORT.md`, `PERFORMANCE_BASELINE.md`, `PERFORMANCE_REPORT.md`, `SECURITY_REPORT.md`, `KNOWN_LIMITATIONS.md`, `CHANGELOG.md`, `RELEASE_NOTES.md`, `HANDOFF.md`
- **User Guides (`docs/guides/`):** `INSTALL_GUIDE.md`, `USER_GUIDE.md`, `SMART_METER_GUIDE.md`, `PSU_CALIBRATION_GUIDE.md`, `EVN_TARIFF_GUIDE.md`, `SENSOR_TROUBLESHOOTING_GUIDE.md`
- **Technical Reports (`docs/reports/`):** `ACCURACY_REPORT.md`, `DEPENDENCIES_AND_LICENSES.md`
