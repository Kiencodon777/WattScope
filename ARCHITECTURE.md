# ARCHITECTURE.md — Kiến trúc Hệ thống WattScope – PC Energy Monitor

**Phiên bản:** 1.0 (M1 Frozen Architecture)  
**Nền tảng:** Windows 10 / Windows 11 64-bit (`win-x64`), `.NET 8.0 LTS` (`net8.0` / `net8.0-windows`)

---

## 1. Tổng quan Kiến trúc 16 Module Độc lập

WattScope tách biệt hoàn toàn lớp thu thập nền (Service / User-Mode Host), các engine tính toán thuần túy (`net8.0`), lớp lưu trữ SQLite WAL, và giao diện người dùng WPF MVVM nhằm đảm bảo:
- Theo dõi liên tục 24/7 ngay cả khi đóng cửa sổ UI hoặc khóa màn hình.
- Tách rời thuật toán thuần túy khỏi API Win32 để kiểm thử xác định 100% bằng unit/integration tests.
- Không trùng lặp logic nghiệp vụ giữa Service và UI thông qua hợp đồng đóng băng trong `WattScope.Core`.

```text
+-----------------------------------------------------------------------------+
|                               WattScope.UI (WPF)                            |
|  14 Sidebar Pages | Custom Canvas Charts | Mini Monitor | System Tray       |
+--------------------------------------+--------------------------------------+
                                       | Named Pipe IPC (WattScope.Telemetry.v1)
                                       | ACL: LocalSystem + Admins + AuthUsers
                                       |      DENY NetworkSid (S-1-5-2)
+--------------------------------------v--------------------------------------+
|                      WattScope.BackgroundService                            |
|  Windows Service (LocalSystem) OR Single-Instance --user-mode Host          |
|  Mutex: Global\WattScope.BackgroundHost.Mutex | SystemEvents | WM_DEVICECHANGE
+---+------------+------------+------------+------------+------------+--------+
    |            |            |            |            |            |
    v            v            v            v            v            v
[Hardware]  [Telemetry]  [PowerEst.]  [EnergyEng.]  [SmartMeter]  [Analytics]
(LHM,NVML,  (Normalize,  (Dedup,      (Trapezoid,   (MQTTv4,HA,   (AppProfiler,
 ADLX,RAPL,  Stale/NaN,   Component    Monotonic,    Shelly,Tapo,  Forecast,Sim,
 NonWake)    CapMatrix)   Models,PSU)  Gaps,Sync)    HID,DPAPI)    CSV/XLSX/PDF)
    |            |            |            |            |            |
    +------------+------------+-----+------+------------+------------+
                                    |
        +---------------------------+---------------------------+
        v                           v                           v
[BillingEngine]              [TariffUpdater]             [Database (SQLite WAL)]
(EVN 2892/QĐ-BCT,            (EVN/MOIT/ChinhPhu          (Batched writes, Rollups,
 Mid-cycle, Daily            HTTPS adapters, Fail-        Online Backup, FK-safe
 Largest-Remainder)          closed SHA-256 cache)        Retention, IntegrityCheck)
```

---

## 2. Danh mục 16 Project & Ranh giới Phụ thuộc

| Project | Target Framework | Vai trò chính | Phụ thuộc Project |
|---|---|---|---|
| `WattScope.Core` | `net8.0` | Models, Enums, 12 Interfaces, IPC DTOs, Path Resolution, EVN Seed, Localization Keys | *(Không)* |
| `WattScope.Hardware` | `net8.0-windows` | `WindowsEnergyMeterProvider`, `NvmlGpuProvider`, `AdlxGpuProvider`, `LhmHardwareProvider`, `WmiInventoryProvider`, `DdcCiMonitorProvider`, `PassivePowerStateProbe` | `Core` |
| `WattScope.Telemetry` | `net8.0` | `TelemetryNormalizer`, Sensor Capability Matrix, NaN/Overflow/Stale guards, Driver TDR & topology tracker | `Core` |
| `WattScope.PowerEstimator` | `net8.0` | Overlap deduplication (`PKG` vs `PP0`/`PP1`, `TGP` vs Core/VRAM/Fan), Component Estimation Models, PSU 80 PLUS Curve, `VA` vs `W` rules | `Core` |
| `WattScope.EnergyEngine` | `net8.0` | Trapezoidal integration, Monotonic clock (`Stopwatch.GetTimestamp()`), Sleep/Crash gap reconciliation, Smart Meter counter wrap/reset | `Core` |
| `WattScope.BillingEngine` | `net8.0` | EVN 5-tier progressive math, Fixed/Avg, Mid-cycle tariff/VAT/tier proration, Household incremental, Largest-Remainder daily reconciliation | `Core` |
| `WattScope.TariffUpdater` | `net8.0` | Multi-source official HTTPS adapters (`evn.com.vn`, `cskh.evnspc.vn`, `moit.gov.vn`, `chinhphu.vn`, `baochinhphu.vn`), exponential backoff, fail-closed validation | `Core` |
| `WattScope.Database` | `net8.0` | SQLite WAL, schema migrations, batched writer, integrity check, SQLite Online Backup/Restore, FK-safe energy-preserving downsampling | `Core` |
| `WattScope.SmartMeter` | `net8.0-windows` | `MQTTnet` v4 TLS/auth client, Home Assistant REST, Shelly Gen2, Tapo, ESPHome, USB HID UPS, Cross-session Credential/DPAPI secret store | `Core` |
| `WattScope.Analytics` | `net8.0` | App Energy Profiler (`0.55 CPU + 0.30 GPU + 0.10 Disk + 0.05 Mem` + Conservation invariant), Forecast/Simulator, Insights, CSV/JSON/XLSX/PDF (`WindowsFontResolver`) | `Core` |
| `WattScope.Calibration` | `net8.0` | Hybrid workload calibration (`P_ext` vs `P_est`), PSU curve solver, Monitor brightness power calibration | `Core` |
| `WattScope.Notifications` | `net8.0-windows` | Budget/Spike/Disconnect/Tariff/DB alert rules, per-rule anti-spam cooldowns, `H.NotifyIcon.Wpf` balloon & toast dispatch | `Core` |
| `WattScope.BackgroundService` | `net8.0-windows` | `Exe` host (Windows Service + `--user-mode`), Single-instance Mutex, `SystemEvents.PowerModeChanged`, `WM_DEVICECHANGE`, Named Pipe Server | Toàn bộ engine + `Core` |
| `WattScope.UI` | `net8.0-windows` | `WinExe` (`WattScope.exe`), WPF Liquid Glass/Fluent, 14 Sidebar Pages, custom `Canvas`/`DrawingVisual` charts, Mini Monitor, Tray | `Core`, `Analytics`, `BillingEngine`, `TariffUpdater`, `Calibration`, `Database`, `PowerEstimator`, `SmartMeter`, `Notifications` |
| `WattScope.Installer` | `net8.0-windows` | `WinExe` (`WattScopeSetup.exe`), GUI/CLI native setup, `%ProgramData%\WattScope` ACL, Windows Service registration, clean uninstaller (keep/delete DB option) | `Core` |
| `WattScope.Tests` | `net8.0-windows` | xUnit automated test suite (AC-1, AC-2, AC-3, DB retention, Pipe ACL, IPC, isolated `SimulatedSensorProvider`) | Tất cả dự án kiểm thử |

---

## 3. Luồng Dữ liệu Thời gian thực (Sampling -> Integration -> Persistence -> UI)

1. **Discovery & Non-Waking Guard:** Khi khởi động hoặc khi có sự kiện `WM_DEVICECHANGE` / chu kỳ PnP 30s, `Hardware` cập nhật danh sách thiết bị. Trước khi đọc NVML/ADLX hoặc SMART HDD, kiểm tra `DEVPKEY_Device_PowerData` (D0 vs D3) và `IOCTL_STORAGE_CHECK_POWER_MODE` (Active vs Standby).
2. **Collection & Normalization:** Các provider chạy song song theo chu kỳ (`500ms`, `1s`, `2s`, `5s`, `Adaptive`, `LowPower`). `TelemetryNormalizer` loại bỏ NaN/Infinity/âm/`>10kW`, đánh dấu `Stale` nếu vượt quá `max(5s, 3 * interval)`, cập nhật `SensorCapabilityEntry`.
3. **Deduplication & Power Estimation:** `PowerEstimator` khử chồng lấn miền đo, bổ sung mô hình cho thành phần thiếu cảm biến (đánh dấu `Estimated`), tính `P_DC`, nội suy hiệu suất PSU `eta(L)` ra `P_PC_AC`, `P_PSU_Loss`, và `P_Total`. Nếu Smart Meter ở chế độ toàn dàn (`WholeSetupAc`), `P_Total` dùng `ExternalMeasured` còn cảm biến nội bộ chỉ phục vụ phân tách thành phần.
4. **Energy Integration & Gap Protection:** `EnergyEngine` dùng `Stopwatch.GetTimestamp()` tính `DeltaTime_seconds` miễn nhiễm đổi giờ Windows/DST/múi giờ, tích phân hình thang khi bước hợp lệ và ghi nhận `EnergyGapRecord` khi Sleep/Hibernate/Shutdown/Crash/Disconnect.
5. **Batched Persistence & Rollup:** `Database` gom mẫu theo lô trong transaction SQLite WAL (giảm Disk I/O), định kỳ dồn mẫu `raw (7d) -> minute (90d) -> hour (2y) -> day` trong một transaction kiểm tra bảo toàn `SUM(energy_wh)`.
6. **IPC & UI Rendering:** `UI` nhận `LiveSnapshotDto` qua Named Pipe `WattScope.Telemetry.v1` và vẽ bằng `DrawingVisual`/`Canvas` tùy biến (không dùng WebView2/Chromium hay thư viện chart nặng), giữ bộ nhớ UI dưới ngưỡng 150 MB.

---

## 4. Quy ước Đường dẫn Dữ liệu & Bảo mật IPC

- **Chế độ Portable** (có tệp `portable.flag` cạnh `WattScope.exe`): `./data/wattscope.db`.
- **Chế độ Service / Cài đặt hệ thống**: `%ProgramData%\WattScope\wattscope.db` (Installer cấp quyền `Users: Modify` trên thư mục `%ProgramData%\WattScope`, ngoại trừ `secrets.dat` chỉ cấp `SYSTEM` + `Administrators`).
- **Chế độ User-Mode đơn lẻ (`--user-mode`)**: `%LocalAppData%\WattScope\wattscope.db` (có thể ghi đè qua `--data-dir <path>`).
- **Bảo mật Named Pipe:** `PipeSecurity` cho phép `LocalSystem (S-1-5-18)`, `BuiltinAdministrators (S-1-5-32-544)`, `AuthenticatedUsers (S-1-5-11)` đọc/ghi cục bộ, và **từ chối tuyệt đối (`Deny`)** `NetworkSid (S-1-5-2)` với `MaxNumberOfServerInstances = 1`.
- **Single-Instance Exclusion:** UI chỉ khởi chạy `--user-mode` host nếu `ServiceController("WattScopeService")` không ở trạng thái `Running`/`StartPending` VÀ khóa `Global\WattScope.BackgroundHost.Mutex` chưa bị giữ.
