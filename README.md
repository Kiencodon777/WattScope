# WattScope – PC Energy Monitor (v2.2 Hybrid Rust + Minimal Liquid Glass Edition)

**WattScope** is a native, ultra-lightweight Windows 10/11 64-bit (**Rust native background service** + **WPF / .NET 8 Minimal Liquid Glass UI**) application for real-time PC power telemetry, `kWh` energy integration, Vietnamese EVN electricity cost tracking (`VNĐ`), smart meter integration, and cost forecasting.

> **Simple outside. Intelligent inside.** — Clean 5-page Minimal Liquid Glass interface in Vietnamese (`vi-VN`, default) & English (`en-US`), backed by a **~6 MB RAM** native Rust 24/7 collector daemon communicating over Named Pipes (`WattScope.Telemetry.v1`) and a shared SQLite WAL database.

![WattScope V2 Dark Overview](docs/screenshots/v2/overview_dark.png)

---

## Highlights (v2.2.0 — Hybrid Rust Collector + WPF UI)

- **Native Rust 24/7 Background Collector (`src/WattScope.BackgroundService.Rs`, New in v2.2.0):**
  - Drop-in replacement for `WattScope.BackgroundService.exe` (`2.15 MB` single native x64 binary with statically bundled SQLite3, zero `.NET` runtime / GC / WMI COM overhead).
  - **Measured 30s Steady-State Benchmark (Intel i5-11400F + NVIDIA GTX 1050 Ti + MSI MP223):**
    - **Working Set RAM:** `6.05 MB` avg (`6.46 MB` peak) — **`-92.6%`** vs .NET 8 v2.1.0 (`81.88 MB`) and **`-97.0%`** vs v2.0.0 (`199.05 MB`).
    - **Private Memory:** `22.60 MB` avg — **`-77.7%`** vs .NET 8 v2.1.0 (`101.36 MB`) and **`-87.1%`** vs v2.0.0 (`175.83 MB`).
    - **CPU / IPC:** `0.278%` avg CPU across 12 logical cores; Named Pipe IPC RTT `p50 = 0.83 ms`, `p99 = 1.05 ms`.
  - **Zero-WMI Native Sensors:** Windows PDH `Energy Meter` (CPU RAPL) & `PhysicalDisk`, dynamic `nvml.dll` (incl. `nvmlDeviceGetSamples` for GTX 1050 Ti), Registry EDID + `dxva2.dll` DDC/CI monitor brightness, SMBIOS (`GetSystemFirmwareTable(RSMB)`) RAM/Motherboard inventory, `DeviceIoControl` storage classification, ToolHelp32 per-process energy attribution, native `WinHTTP` EVNSPC retail tariff verification, and full Windows SCM Service (`WattScopeService`) + Suspend/Resume power event support.
  - **100% Drop-In Compatibility:** Speaks the exact `WattScope.Telemetry.v1` length-prefixed Named Pipe protocol (all 16 commands) and shares `C:\ProgramData\WattScope\wattscope.db` with the unchanged WPF Liquid Glass UI (`WattScope.exe` — `0 MB` RAM when closed).
- **SQLite Anti-Bloat & UI Low-Memory Optimization (v2.1.0+):**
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
- `src/WattScope.BackgroundService.Rs` — **Primary release collector**: native Rust Windows Service / User-Mode daemon (`WattScope.BackgroundService.exe`, `2.15 MB`, `~6 MB` WS RAM 24/7)
- `src/WattScope.BackgroundService` — Legacy .NET 8 Windows Service / User-Mode collector (`net8.0-windows`, kept as optional `-UseDotNetCollector` fallback & reference test harness)
- `src/WattScope.UI` — Minimal Liquid Glass WPF app (`WattScope.exe`, `net8.0-windows`)
- `src/WattScope.Installer` — Standalone WPF + CLI Setup & Clean Uninstaller (`WattScopeSetup.exe`, `net8.0-windows`)
- `tests/WattScope.Tests` — Automated xUnit verification suite (`117 / 117` passing, including live C# `IpcPipeClient` ↔ Rust Collector ↔ SQLite interop) + `4 / 4` Rust unit tests

---

## Quick Start (Build, Test & Package)

**Prerequisites:** Windows 10/11 64-bit, [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), [Rust toolchain (`x86_64-pc-windows-msvc`)](https://rustup.rs/) (optional: pass `-UseDotNetCollector` to `build-release.ps1` to build without Rust).

```powershell
# 1. Build & Test Native Rust Collector + All 117 C# Tests + Package Release into dist\
powershell -ExecutionPolicy Bypass -File .\scripts\package.ps1

# 2. (Optional) Upgrade Existing Install & Compact Legacy Bloated DB (Run as Administrator)
powershell -ExecutionPolicy Bypass -File .\scripts\upgrade-and-compact-db.ps1
```

---

## Documentation

- **User Guide (Vietnamese):** [USER_GUIDE_VI.md](USER_GUIDE_VI.md)
- **V2 / V2.1 Release Notes & Audits:** [CHANGELOG_V2.md](CHANGELOG_V2.md), [UI_UX_AUDIT_V2.md](UI_UX_AUDIT_V2.md), [FEATURE_REVIEW_V2.md](FEATURE_REVIEW_V2.md), [VISUAL_TEST_REPORT.md](VISUAL_TEST_REPORT.md), [PERFORMANCE_COMPARISON_V2.md](PERFORMANCE_COMPARISON_V2.md), [MEASUREMENT_ACCURACY_REPORT.md](MEASUREMENT_ACCURACY_REPORT.md), [KNOWN_LIMITATIONS.md](KNOWN_LIMITATIONS.md)
- **Detailed Guides (`docs/guides/`):** `INSTALL_GUIDE.md`, `USER_GUIDE.md`, `SMART_METER_GUIDE.md`, `PSU_CALIBRATION_GUIDE.md`, `EVN_TARIFF_GUIDE.md`, `SENSOR_TROUBLESHOOTING_GUIDE.md`
- **Architecture & Dependencies:** `ARCHITECTURE.md`, `RESEARCH_REPORT.md`, `ENERGY_MODEL.md`, `BILLING_SPECIFICATION.md`, `SECURITY_REPORT.md`, `docs/reports/DEPENDENCIES_AND_LICENSES.md`
