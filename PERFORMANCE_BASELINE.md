# WattScope – PC Energy Monitor: Performance Baseline (`PERFORMANCE_BASELINE.md`)

**Measurement Date:** 2026-12-18T08:47:25Z  
**Milestone:** M6 (Pre-Optimization Baseline)  
**Benchmark Script:** `scripts/benchmark.ps1` (`-DurationSeconds 10 -Configuration Release`)  
**Host Environment:** Windows 11 Pro (`Microsoft Windows NT 10.0.26200.0`, x64), 11th Gen Intel Core i5-11400F (6C / 12 Logical Processors), 16 GB DDR4-3200, NVIDIA GeForce GTX 1050 Ti, Non-Elevated (`Admin: False`), Portable Isolated Stage (`portable.flag`).

---

## 1. Baseline Measurement Summary

| Process | Metric | Measured Baseline | Reference Target | Status vs Target |
|---|---|---|---|---|
| `WattScope.BackgroundService.exe` | Startup Time (to IPC ready) | **4,255.3 ms** | Fast boot | Hotspot (LHM + WMI init) |
| `WattScope.BackgroundService.exe` | CPU Usage (Avg / Max) | **0.944% / 2.044%** | `< 0.50%` | **Above target (+0.444%)** |
| `WattScope.BackgroundService.exe` | Private Memory (Avg / Max) | **89.91 MB / 90.71 MB** | `< 60.0 MB` | **Above target (+29.91 MB)** |
| `WattScope.BackgroundService.exe` | Working Set (Avg / Max) | **154.23 MB / 155.28 MB** | — | Baseline recorded |
| `WattScope.BackgroundService.exe` | GPU Usage (Avg) | **0.00%** | Minimal | Within target |
| `WattScope.BackgroundService.exe` | Disk I/O (Read / Write Avg) | **0.08 KB/s / 22.13 KB/s** | Low | Baseline recorded |
| `WattScope.BackgroundService.exe` | Thread Count / Handle Count | **50 / 1,174** | — | Baseline recorded |
| `WattScope.exe` (UI) | Startup Time (to InputIdle + HWND) | **997.7 ms** | Responsive | Within target |
| `WattScope.exe` (UI) | CPU Usage (Avg / Max) | **0.515% / 1.283%** | Low | Baseline recorded |
| `WattScope.exe` (UI) | Private Memory (Avg / Max) | **99.40 MB / 101.02 MB** | `< 150.0 MB` | **Within target (-50.6 MB)** |
| `WattScope.exe` (UI) | Working Set (Avg / Max) | **163.14 MB / 165.03 MB** | — | Baseline recorded |
| `WattScope.exe` (UI) | GPU Usage (Avg) | **0.00%** | Low | Within target |
| `WattScope.exe` (UI) | Disk I/O (Read / Write Avg) | **22.90 KB/s / 0.11 KB/s** | Low | Baseline recorded |
| `WattScope.exe` (UI) | Thread Count / Handle Count | **32 / 732** | — | Baseline recorded |
| SQLite Database (`wattscope.db`) | Initial DB Size (10s run) | **4.0 KB** | Compact | Within target |

---

## 2. Live Host Telemetry Verified During Benchmark (`Admin: False`)

During the benchmark run, `NamedPipeClientStream` retrieved a live `GetLiveSnapshot` & `GetServiceStatus` payload from `WattScope.BackgroundService.exe`:
- **Active Providers:** `WindowsEnergyMeter`, `NvmlGpuProvider`, `AdlxGpuProvider`, `IntelGpuProvider`, `DdcCiMonitorProvider`, `LibreHardwareMonitor`, `WmiInventoryProvider`.
- **CPU (`WindowsEnergyMeter` `RAPL_Package0_PKG`):** `20.76 W` (`HardwareReported`, Confidence `High ±4%`). Sub-domains `PP0` (`12.48 W`), `PP1`, and LHM CPU sub-sensors properly deduplicated (`ExcludedSensorIds`).
- **GPU (`NvmlGpuProvider` GTX 1050 Ti):** `NVML_ERROR_NOT_SUPPORTED` on shunt -> `29.68 W` (`Estimated`, `±20%`, bounded by `EnforcedPowerLimit = 75.0 W`, `clock = 1759/1911 MHz`, `temp = 37°C`, `fan = 30%`).
- **Monitor (`DdcCiMonitorProvider` MSI MP223):** `DDC/CI brightness = 100%` -> `38.00 W` (`Estimated`, `±20%`).
- **RAM (`2x DDR4-3200 16 GB`):** `5.77 W` (`Estimated`, `±25%`).
- **Motherboard (`ASUSTeK PRIME H510M-K R2.0`, 3 non-GPU PCIe):** `18.00 W` base (+ VRM model).
- **Storage (`WDC WD800JD-75MSA3`, `ST3500312CS`, `TEAM T253LE240G`) + USB/HID (3 endpoints):** `9.50 W + 1.75 W`.
- **Synthesized Totals:** `P_DC = 85.47 W`, `P_PC_AC = 106.54 W` (`eta = 80.22% @ 15.54% load`), `P_PSU_Loss = 21.08 W`, `P_Monitors = 38.00 W`, **`P_Total = 144.54 W`**.

---

## 3. Identified Optimization Hotspots for M7

1. **Background Service CPU (`0.944%` vs `< 0.50%` target):**
   - `CompositeHardwareProvider.PollAsync()` polls all 7 providers every `1s` cycle, including `LibreHardwareMonitorProvider` (`Computer.Accept(UpdateVisitor)`), `GpuEngineCounterReader.SampleUtilizationByLuid()` (PerformanceCounter category enumeration), and `WmiInventoryProvider` (`PhysicalDisk` / `Processor` / memory utilization queries).
   - `AppEnergyProfiler` calls `Process.GetProcesses()` and queries `GetProcessIoCounters` / `TotalProcessorTime` across all OS processes on every app sample interval.
   - **M7 Targets:** Cache static hardware topology/WMI metadata and `PerformanceCounter` handles across polls, skip inactive/non-Admin LHM sub-trees on unprivileged cycles, and throttle `Process.GetProcesses()` + `GPU Engine` instance enumeration to 3–5s intervals.
2. **Background Service Startup (`4,255.3 ms`) & Private Memory (`89.91 MB` vs `< 60 MB` target):**
   - `LibreHardwareMonitorProvider.InitializeAsync()` synchronously probes all LHM hardware groups (motherboard/storage/network/PSU/controller) before opening the Named Pipe, plus `GCSettings` / large `PerformanceCounterCategory.GetInstanceNames()` string allocations.
   - **M7 Targets:** Defer non-critical LHM sub-sensors or disable unused LHM subsystems (`IsNetworkEnabled`, `IsControllerEnabled`) when not needed, pre-open IPC/cache topology asynchronously, and tune GC (`ServerGC=false`, `RetainVM=false` workstation GC) + `TrimExcess` on transient process lists.
3. **UI Polling CPU (`0.515%`) & Pipe Allocation:**
   - `AppStateStore.PollOnceAsync` opens a new `NamedPipeClientStream` per second (`GetLiveSnapshot` + `GetServiceStatus`). Reusing or batching status inside `LiveSnapshotDto` avoids double pipe connects every second.
4. **Disk Write I/O (`22.13 KB/s` in Service):**
   - `MonitoringHostedService` flushes SQLite batches + Serilog writes every 5s; coalescing/reducing redundant component JSON payloads can trim WAL churn further.
