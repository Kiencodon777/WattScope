# WattScope – PC Energy Monitor (v2.1 Minimal Liquid Glass Edition)

**WattScope** is a native, ultra-lightweight Windows 10/11 64-bit (`.NET 8 LTS`, C# 12, WPF + decoupled Windows Background Service) application for real-time PC power telemetry, `kWh` energy integration, Vietnamese EVN electricity cost tracking (`VNĐ`), smart meter integration, and cost forecasting.

> **Simple outside. Intelligent inside.** — Clean 5-page Minimal Liquid Glass interface in Vietnamese (`vi-VN`, default) & English (`en-US`), backed by a 16-project modular telemetry & SQLite WAL engine.

![WattScope V2 Dark Overview](docs/screenshots/v2/overview_dark.png)

---

## Highlights (v2.1.0)

- **Ultra-Low Memory Footprint & Zero DB Bloat (New in v2.1.0):**
  - Native `.NET 8` low-memory GC configuration (`System.GC.ConserveMemory = 9`, `RetainVM = false`, Workstation GC, `HeapHardLimit`: `80 MB` Service / `96 MB` UI) baked directly into `runtimeconfig.template.json` — no external scripts or Scheduled Tasks required.
  - Built-in native Working Set trimmer (`MemoryTrimmer` via `psapi.dll` `EmptyWorkingSet`) automatically trims RAM on close-to-tray, post-startup, and every 5 minutes in the background.
  - SQLite low-RAM & anti-bloat engine: `PRAGMA cache_size=-2000`, `mmap_size=0`, `wal_autocheckpoint=1000`, `journal_size_limit=8MB`, `auto_vacuum=INCREMENTAL`, automatic post-materialization pruning of `component_samples_raw` beyond a 1-hour diagnostic buffer, 15-second energy-preserving aggregation for `app_energy_samples` (default 3-day raw retention with permanent daily rollups), automatic hourly compaction (`VACUUM` / `incremental_vacuum`), and instant UI startup (`EnsureReadyForUiAsync`).
- **Minimal Liquid Glass UI (`WattScope.UI`):**
  - 5 focused navigation pages (`Tổng quan`, `Thiết bị`, `Lịch sử`, `Tiền điện`, `Cài đặt`) with collapsible sidebar, **Cơ bản (Simple)** vs **Nâng cao (Advanced)** mode, Dark & Light (WCAG AA) themes, Windows 11 Mica/Acrylic, Reduce Motion & Fullscreen Game auto-dimming, floating **Mini Monitor**, System Tray controls, and 3-step First-Run setup wizard.
  - Full `vi-VN` / `en-US` localization (`238 / 238` key parity) and high-contrast custom `ControlTemplate`s for all WPF controls (`ComboBox`, `DatePicker`, `Calendar`, `ContextMenu`, `ScrollBar`, `DataGrid`).
- **Real Hardware Telemetry & Overlap Deduplication (`WattScope.Hardware`, `WattScope.PowerEstimator`):**
  - Non-Admin Intel/AMD CPU RAPL via Windows `Energy Meter` (EMI) & ACPI `Power Meter` (PMI) without disabling Secure Boot / HVCI.
  - Runtime-loaded NVIDIA NVML (`nvml.dll`, including `nvmlDeviceGetSamples` for Pascal GPUs like GTX 1050 Ti), AMD ADLX/ADL2, Intel IGCL, DDC/CI monitor brightness (`dxva2.dll`) with verified monitor profiles (e.g. MSI MP223 `8.5–22 W`), WMI inventory, and `LibreHardwareMonitorLib 0.9.6` (`MPL-2.0`).
  - Passive D3 GPU & HDD standby probes so sleeping GPUs/drives are never woken; strict cross-provider overlap deduplication and 80 PLUS load-dependent PSU efficiency curves.
- **Exact `kWh` Integration & Verified Vietnam EVN Billing (`WattScope.EnergyEngine`, `WattScope.BillingEngine`, `WattScope.TariffUpdater`):**
  - Monotonic-clock trapezoidal integration with Sleep/Hibernate/Crash gap isolation (no false power extrapolation across offline gaps).
  - Supports **EVN 5-tier progressive billing** (live-verified Decision `2892/QĐ-BCT` from `01/11/2026`: `1.901 / 2.289 / 2.894 / 3.456 / 3.844 đ/kWh` + `8% VAT`), **Fixed Rate** (rental/custom), and **Household Incremental** (`PC_Cost = Bill(Base + PC) - Bill(Base)`) with `0 VNĐ` daily reconciliation drift.
- **Continuous Background Monitoring & Smart Meters (`WattScope.BackgroundService`, `WattScope.SmartMeter`):**
  - Runs independently as a Windows Service (`WattScopeService` with SCM auto-recovery) or `--user-mode` host via low-latency Named Pipes IPC (`p99 ≈ 1.17 ms`).
  - Closing the UI frees UI RAM while the collector keeps accumulating `kWh` and cost into SQLite.
  - Supports Shelly, Home Assistant, ESPHome, MQTT (`MQTTnet`), TP-Link Tapo, and USB HID UPS with local DPAPI secret protection.

---

## Screenshots

| Overview (Light) | Devices & Power Flow | History (Gap-Aware) | Electricity Billing (EVN) |
|---|---|---|---|
| ![Overview Light](docs/screenshots/v2/overview_light.png) | ![Devices Dark](docs/screenshots/v2/devices_dark.png) | ![History Dark](docs/screenshots/v2/history_dark.png) | ![Billing Dark](docs/screenshots/v2/billing_dark.png) |

---

## Solution Architecture (16 Projects)

- `src/WattScope.Core` — Domain models, enums, interfaces, IPC DTOs, `MemoryTrimmer`, `WattScopeFormatter`, localization catalog (`net8.0`)
- `src/WattScope.Hardware` — Hardware sensor providers & passive power-state probes (`net8.0-windows`)
- `src/WattScope.Telemetry` — Normalization, anomaly/stale guards, topology tracking (`net8.0`)
- `src/WattScope.PowerEstimator` — Overlap deduplication, component power models, 80 PLUS PSU curves (`net8.0`)
- `src/WattScope.EnergyEngine` — Monotonic-clock trapezoidal/counter `kWh` integration & gap isolation (`net8.0`)
- `src/WattScope.BillingEngine` — Vietnam EVN progressive, fixed, mid-cycle, household incremental billing (`net8.0`)
- `src/WattScope.TariffUpdater` — Fail-closed HTTPS official EVN/EVNSPC/MOIT/ChinhPhu parser & cache (`net8.0`)
- `src/WattScope.Database` — SQLite WAL persistence, migrations, incremental rollups, compaction & Online Backup (`net8.0`)
- `src/WattScope.SmartMeter` — MQTT / Home Assistant / Shelly / ESPHome / Tapo / HID UPS & DPAPI secret store (`net8.0-windows`)
- `src/WattScope.Analytics` — App Energy Profiler, Power State detector, Forecaster/Simulator, CSV/JSON/XLSX/PDF exporters (`net8.0`)
- `src/WattScope.Calibration` — Hybrid AC calibration & PSU curve fitting (`net8.0`)
- `src/WattScope.Notifications` — Anti-spam alert engine (`net8.0-windows`)
- `src/WattScope.BackgroundService` — WPF-free Windows Service / User-Mode collector & Named Pipe IPC server (`net8.0-windows`)
- `src/WattScope.UI` — Minimal Liquid Glass WPF app (`WattScope.exe`, `net8.0-windows`)
- `src/WattScope.Installer` — Standalone WPF + CLI Setup & Clean Uninstaller (`WattScopeSetup.exe`, `net8.0-windows`)
- `tests/WattScope.Tests` — Automated xUnit verification suite (`116 / 116` passing)

---

## Quick Start (Build, Test & Package)

**Prerequisites:** Windows 10/11 64-bit, [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
# 1. Build Release & Run All 116 Automated Tests
dotnet build WattScope.sln -c Release
dotnet test WattScope.sln -c Release --no-build

# 2. Security & Dependency Vulnerability Audit
dotnet list WattScope.sln package --vulnerable --include-transitive

# 3. Package Standalone Executables, Portable ZIP & Installer into dist\
powershell -ExecutionPolicy Bypass -File .\scripts\package.ps1

# 4. (Optional, Run as Administrator) Upgrade Existing Install & Compact Legacy Bloated DB
powershell -ExecutionPolicy Bypass -File .\scripts\upgrade-and-compact-db.ps1
```

---

## Documentation

- **User Guide (Vietnamese):** [USER_GUIDE_VI.md](USER_GUIDE_VI.md)
- **V2 / V2.1 Release Notes & Audits:** [CHANGELOG_V2.md](CHANGELOG_V2.md), [UI_UX_AUDIT_V2.md](UI_UX_AUDIT_V2.md), [FEATURE_REVIEW_V2.md](FEATURE_REVIEW_V2.md), [VISUAL_TEST_REPORT.md](VISUAL_TEST_REPORT.md), [PERFORMANCE_COMPARISON_V2.md](PERFORMANCE_COMPARISON_V2.md), [MEASUREMENT_ACCURACY_REPORT.md](MEASUREMENT_ACCURACY_REPORT.md), [KNOWN_LIMITATIONS.md](KNOWN_LIMITATIONS.md)
- **Detailed Guides (`docs/guides/`):** `INSTALL_GUIDE.md`, `USER_GUIDE.md`, `SMART_METER_GUIDE.md`, `PSU_CALIBRATION_GUIDE.md`, `EVN_TARIFF_GUIDE.md`, `SENSOR_TROUBLESHOOTING_GUIDE.md`
- **Architecture & Dependencies:** `ARCHITECTURE.md`, `RESEARCH_REPORT.md`, `ENERGY_MODEL.md`, `BILLING_SPECIFICATION.md`, `SECURITY_REPORT.md`, `docs/reports/DEPENDENCIES_AND_LICENSES.md`
