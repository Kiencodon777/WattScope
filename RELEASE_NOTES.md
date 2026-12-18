# WattScope – PC Energy Monitor v1.0.0 Release Notes

**Release Date:** 2026-12-18  
**Target Platform:** Windows 10 / Windows 11 64-bit (`win-x64`, `.NET 8.0 LTS`)

---

## Highlights

- **Real-Time Telemetry & Honest Power Attribution:**
  - Non-Admin CPU Package power via Windows `Energy Meter` (RAPL EMI), NVIDIA NVML (`nvml.dll` runtime load with bounded estimation for shuntless cards like GTX 1050 Ti), AMD ADLX/ADL2, Intel IGCL, DDC/CI monitor brightness modeling, WMI hardware inventory, and `LibreHardwareMonitorLib 0.9.6` (`MPL-2.0`) with passive D3 GPU and `IOCTL_STORAGE_CHECK_POWER_MODE` standby guards.
  - Strict overlap deduplication (`PKG` vs `PP0`/`PP1`, `GpuBoard` vs `Core`/`VRAM`/`Fans`, external whole-setup AC vs internal `P_PC_AC`) and explicit `MeasurementType` + `ConfidenceInfo` metadata on every sample.
- **EVN Vietnam Billing & Tariff Management (`vi-VN`, `Asia/Ho_Chi_Minh`):**
  - Exact `decimal` progressive tier math (reference seed `EVN-2892-QD-BCT-2026-11-01`), fixed rate, average reference rate, mid-cycle rate/VAT/tier-count proration, household incremental cost, and 0 VNĐ drift daily reconciliation.
  - Multi-source HTTPS Tariff Updater with fail-closed validation and offline fallback.
- **Local-First SQLite Storage & Exports:**
  - SQLite WAL database with startup `PRAGMA integrity_check`, live Online Backup/Restore, FK-safe energy-preserving downsampling, and exports to CSV (UTF-8 BOM), JSON, Excel (`.xlsx`), and Vietnamese PDF (`PDFsharp 6.2.4` + `WindowsFontResolver`).
- **Liquid Glass / Fluent WPF UI:**
  - 14 navigation pages, custom `Canvas` interactive charts, Dark/Light/System themes, `vi-VN` / `en-US` localization, `MiniMonitorWindow`, and System Tray icon.

## Release Artifacts (`dist/`)
- `dist/WattScopeSetup.exe` (`9.92 MB`) — Standalone WPF + CLI Windows Installer/Uninstaller (supports `--keep-data` & `--purge-data` uninstall).
- `dist/WattScope-Portable.zip` (`9.58 MB`) — Portable archive (`portable.flag`, `./data/wattscope.db`).
- `dist/WattScope.exe` (`18.56 MB`) & `dist/WattScope.BackgroundService.exe` (`24.98 MB`) — Single-file Release executables (`dist/app/` also provides multi-file layout).

## Verification & Known Limitations
- **Automated Tests:** `80 / 80` passing (`0 Failed`, `0 Skipped`).
- **NuGet Vulnerability Scan:** `0` vulnerable direct or transitive packages across all 16 projects.
- **Benchmarks (`scripts/benchmark.ps1`):** Background Service startup improved from `4,255.3 ms` to `2,753.0–3,014.2 ms`; CPU avg reduced from `0.944%` to `0.455–0.573%`; UI private memory `104–117 MB` (`< 150 MB`); Service private memory `86.91 MB` (above `< 60 MB` target — see `PERFORMANCE_REPORT.md`).
- **Explicit `NOT VERIFIED` Items:** External physical AC wattmeter comparison, multi-hour soak tests (1h/8h/24h), live physical S3 sleep/wake cycles, live Session 0 Windows Service reboot auto-start, live EVN web portal scraping, and AMD/Intel Arc/physical smart meter hardware remain `NOT VERIFIED` (`KNOWN_LIMITATIONS.md`).
