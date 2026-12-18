# WattScope – PC Energy Monitor: Performance Report (`PERFORMANCE_REPORT.md`)

**Report Date:** 2026-12-18  
**Milestone:** M7 Continuation Round (Post-WPF Decoupling Verification)  
**Benchmark Script:** `scripts/benchmark.ps1` (`-DurationSeconds 15 -Configuration Release`, 12 Logical Processors, Windows 11 Pro Build `26200`, Intel Core i5-11400F, NVIDIA GTX 1050 Ti, `Admin: False`, Portable Isolated Stage)  
**Automated Test Suite:** **89 / 89 Passed** (`0 Failed`, `0 Skipped`, Release build `0 Warnings, 0 Errors`)

---

## 1. Optimization & WPF-Decoupling Summary (`Measure -> Analyze -> Fix -> Retest -> Compare`)

### Root Causes Addressed Across M7 & Continuation Round
1. **M7 Startup & Polling Optimization (`4,255.3 ms` -> `2,753.0–3,014.2 ms` startup, `0.944%` -> `0.514%` avg CPU):**
   - Cached `GpuEngineCounterReader` adapter enumeration (30s) & utilization map (1.5s), skipped blocked Ring0 LHM trees when non-Admin, cached `PhysicalDisk` `PerformanceCounter` handles & 5s DDC/CI reads, throttled `Process.GetProcesses()` attribution to 3s, eliminated duplicate startup capability poll, and embedded `ServiceStatusDto` in `LiveSnapshotDto`.
2. **WPF Dependency Footprint in BackgroundService & Notifications (`86.91 MB avg / 87.89 MB max` Private Memory -> `< 60 MB` target exceeded):**
   - `WattScope.BackgroundService.csproj` previously set `<UseWPF>true</UseWPF>` for `SystemLifecycleMonitor`'s `HwndSource`/`Dispatcher` and transitively pulled `H.NotifyIcon.Wpf` via `WattScope.Notifications`.
   - **Continuation Fix:**
     - Moved `TrayIconBalloonSink` into `src/WattScope.UI/Services/TrayIconBalloonSink.cs` and removed `<UseWPF>true</UseWPF>` + `H.NotifyIcon.Wpf` from `src/WattScope.Notifications/WattScope.Notifications.csproj`.
     - Removed `<UseWPF>true</UseWPF>` from `src/WattScope.BackgroundService/WattScope.BackgroundService.csproj` and rewrote `SystemLifecycleMonitor.cs` on a native Win32 hidden top-level message window (`RegisterClassExW`, `CreateWindowExW`, `RegisterDeviceNotificationW`, `GetMessageW`/`TranslateMessage`/`DispatchMessageW`, handling `WM_DEVICECHANGE`, `WM_POWERBROADCAST`, `WM_QUERYENDSESSION`, `WM_ENDSESSION`, `WM_CLOSE`, `WM_DESTROY`) without `PresentationFramework`, `PresentationCore`, `WindowsBase`, or `Microsoft.Win32.SystemEvents`.
   - **Verified Zero WPF Dependency:** `Select-String` on `WattScope.BackgroundService.deps.json`, `WattScope.Notifications.deps.json`, and `dist/app/WattScope.BackgroundService.deps.json` returns **0** matches for `PresentationFramework|PresentationCore|WindowsBase|H\.NotifyIcon`.

---

## 2. Real Measured Comparison (Pre-WPF-Decoupling vs Post-WPF-Decoupling)

*(Measured directly via `scripts/benchmark.ps1 -DurationSeconds 15 -Configuration Release` on the same workstation; no synthetic numbers.)*

### `WattScope.BackgroundService.exe`

| Metric | M6 Baseline | Pre-WPF-Decoupling (M7 Baseline) | Post-WPF-Decoupling Run 1 (`PID 12928`) | Post-WPF-Decoupling Run 2 (`PID 12748`) | Delta vs Pre-Decoupling (M7) | Target & Assessment |
|---|---|---|---|---|---|---|
| **Startup Time (to IPC ready)** | `4,255.3 ms` | `2,753.0–3,014.2 ms` | `7,527.8 ms` *(cold first-launch spike)* | **`2,592.9 ms`** | `-160.1 ms` (`-5.8%`) on warm Run 2 | Fast warm IPC readiness (`2.59 s`) |
| **CPU Usage (Avg)** | `0.944%` | `0.455% / 0.573%` *(mean `0.514%`)* | **`0.527%`** | **`0.513%`** | `+0.006%` (within host noise) | ~`0.51–0.53%` sustained |
| **CPU Usage (Max)** | `2.044%` | `1.400% / 1.666%` | **`1.541%`** | **`1.673%`** | Comparable | Low per-tick spike |
| **Private Memory (Avg)** | `89.91 MB` | `86.91 MB` | **`53.79 MB`** | **`54.10 MB`** | **`-33.12 MB` (`-38.1%`) to `-32.81 MB` (`-37.8%`)** | **`< 60 MB` TARGET ACHIEVED** |
| **Private Memory (Max)** | `90.71 MB` | `87.89 MB` | **`54.72 MB`** | **`55.23 MB`** | **`-33.17 MB` (`-37.7%`) to `-32.66 MB` (`-37.2%`)** | **Strictly `< 60 MB` even at peak** |
| **Working Set (Avg / Max)** | `154.23 / 155.28 MB` | `150.41 / 151.54 MB` | **`120.50 / 121.85 MB`** | **`120.73 / 122.41 MB`** | **`-29.91 MB` (`-19.9%`) avg** | Major physical RAM reduction |
| **Thread Count (Avg)** | `50` | `39` | **`32`** | **`33`** | **`-6` to `-7` threads (`-15.4%` to `-17.9%`)** | No WPF dispatcher/render threads |
| **Handle Count (Avg)** | `1,174` | `1,138` | **`851`** | **`868`** | **`-270` to `-287` handles (`-23.7%` to `-25.2%`)** | Lean Win32 handle footprint |
| **GPU Usage (Avg)** | `0.00%` | `0.00%` | **`0.00%`** | **`0.00%`** | Unchanged | Target met |
| **Disk Read / Write (Avg)** | `0.08 / 22.13 KB/s` | `0.09 / 43.81 KB/s` | `0.09 / 36.26 KB/s` | `0.09 / 36.35 KB/s` | `-17.2%` write vs M7 | Initial DB/WAL creation + 5s batch flush |

### `WattScope.exe` (WPF UI)

| Metric | M6 Baseline | Pre-WPF-Decoupling (M7) | Post-WPF-Decoupling Run 1 (`PID 13996`) | Post-WPF-Decoupling Run 2 (`PID 9448`) | Target & Assessment |
|---|---|---|---|---|---|
| **Startup Time (InputIdle + HWND)** | `997.7 ms` | `1,026.3 ms` | **`987.7 ms`** | **`1,069.2 ms`** | ~`1.0 s` responsive launch |
| **CPU Usage (Avg / Max)** | `0.515% / 1.283%` | `0.578–1.591% / 1.028–3.462%` | **`0.480% / 1.033%`** | **`0.486% / 1.155%`** | Improved (`< 0.5%` avg) |
| **Private Memory (Avg / Max)** | `99.40 / 101.02 MB` | `104.01–116.86 / 108.08–124.03 MB` | **`100.09 / 101.35 MB`** | **`98.94 / 100.82 MB`** | **Well within `< 150 MB` target** |
| **Working Set (Avg / Max)** | — | — | **`166.72 / 168.50 MB`** | **`165.39 / 167.71 MB`** | Stable |
| **GPU Usage (Avg)** | `0.00%` | `0.00%` | **`0.00%`** | **`0.00%`** | Minimal GPU load |
| **Thread Count / Handle Count** | `32 / 732` | `32 / 755–761` | **`31.4 / 736`** | **`31.4 / 733`** | Stable |

---

## 3. Target Assessment Summary

- **Background Service `< 60 MB` Private Memory Target:** **ACHIEVED.** Decoupling WPF from `WattScope.BackgroundService` and `WattScope.Notifications` reduced steady-state service Private Memory from **`86.91 MB` avg (`87.89 MB` max)** down to **`53.79–54.10 MB` avg (`54.72–55.23 MB` max)** — a **`38%`** memory reduction, clearing the `< 60 MB` target by ~`5–6 MB` even at peak.
- **Single-File Binary Size Reduction:** `dist/WattScope.BackgroundService.exe` decreased from `24.98 MB` to **`23.24 MB`** (`24,373,122` bytes).
- **UI `< 150 MB` Private Memory Target:** **ACHIEVED** (`98.94–100.09 MB` avg, `100.82–101.35 MB` max).

### Items `NOT VERIFIED`
- **Multi-hour (1h / 8h / 24h) soak memory-leak & drift stability tests:** `NOT VERIFIED` (outside bounded automated test/benchmark execution window).
