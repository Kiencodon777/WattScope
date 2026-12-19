# So sánh hiệu năng WattScope V1 vs V2 (`PERFORMANCE_COMPARISON_V2.md`)

**Môi trường đo:** Windows 11 Pro (`10.0.26200`), Intel Core i5-11400F (12 logical cores), GTX 1050 Ti, SSD SATA `TEAM T253LE240G`, bản build `Release` (`net8.0-windows`).  
**Nguồn đối chiếu V1:** Phép đo trực tiếp tiến trình V1 đang chạy trước nâng cấp (`v1_benchmark.json` / `v1_benchmark.md`, DB `~58 MB`, `UserMode`).  
**Nguồn đo V2:**
- **Phép đo Live trên DB thật (`~67 MB`, `11.884+` mẫu):** `dist\WattScope.BackgroundService.exe --user-mode` + `dist\WattScope.exe`, đo 10–12 mẫu @ 1 Hz & 60 mẫu IPC tuần tự.
- **Phép đo chuẩn hóa cô lập (`scripts\benchmark.ps1 -DurationSeconds 15 -Configuration Release`):** staging sạch trong `%TEMP%`, đo 15 mẫu @ 1 Hz.

---

## 1. Bảng so sánh tiến trình nền & Giao diện (Live trên DB thật)

### A. `WattScope.BackgroundService.exe` (Dịch vụ thu thập & SQLite)

| Chỉ số | V1 (Tray ẩn) | V2 (Live UI đang mở) | Chênh lệch (V2 vs V1) |
|---|---:|---:|---|
| **Disk Read Rate (Avg)** | **`2.160,33 KB/s`** (~2,11 MB/s) | **`0,11 KB/s`** (synthetic: `1,42 KB/s`) | **Giảm 99,99%** (xóa đọc lặp DB) |
| **Disk Write Rate (Avg)** | `49,31 KB/s` | `43,62 KB/s` (synthetic: `42,60 KB/s`) | **-11,5%** (WAL + rollup tối ưu) |
| **CPU % (Avg / Max, 12 cores)** | `0,449%` / `1,278%` | `0,282%` / `0,899%` | **-37,2% CPU trung bình** |
| **Working Set (Avg / Max)** | `149,04 MB` / `149,45 MB` | `132,78 MB` / `133,12 MB` | **-16,26 MB (-10,9%)** |
| **Private Memory (Avg / Max)** | `75,41 MB` / `75,90 MB` | `66,42 MB` / `66,71 MB` | **-8,99 MB (-11,9%)** |
| **Threads / Handles (Avg)** | `21` / `908` | `29,6` / `956` | +8,6 threads (`4` IPC workers song song) |

### B. `WattScope.exe` (Giao diện WPF) — 3 trạng thái thực tế

| Chỉ số | V1 (Ẩn xuống Tray) | V2 (UI đang mở) | V2 (Đóng giao diện → Tray) | V2 (Thoát hoàn toàn UI) |
|---|---:|---:|---:|---:|
| **CPU % (Avg / Max)** | `0,597%` / `1,162%` | `0,151%` / `0,385%` | **`0,000%` / `0,000%`** | **`0%` (không chạy tiến trình)** |
| **Working Set (Avg)** | `203,13 MB` | `195,94 MB` | `195,93 MB` | **`0 MB` (giải phóng 100%)** |
| **Private Memory (Avg)** | `112,33 MB` | `117,41 MB` | `116,80 MB` | **`0 MB` (giải phóng 100%)** |
| **Disk Read Rate (Avg)** | `25,86 KB/s` | `31,83 KB/s` | **`0,00 KB/s`** | **`0 KB/s`** |
| **Disk Write Rate (Avg)** | `0,09 KB/s` | `0,11 KB/s` | **`0,00 KB/s`** | **`0 KB/s`** |

> **Giải thích kiến trúc Tray vs Thoát UI:** Khi người dùng bấm nút đóng `X` hoặc `"Đóng giao diện (giải phóng RAM)"`, `MainWindow` và các View/ViewModel transient được đóng và `AppStateStore` ngắt toàn bộ timer/polling — giúp CPU và Disk I/O của `WattScope.exe` về **`0%` và `0 KB/s`** dù tiến trình vẫn giữ `NotifyIcon` ở khay hệ thống (~`196 MB` WS do .NET/WPF runtime còn tải). Để giải phóng **100% RAM UI (`0 MB`)**, người dùng chọn `"Thoát hoàn toàn UI (giữ dịch vụ nền)"` trong `Cài đặt` hoặc menu Tray: dịch vụ nền vẫn thu thập mẫu liên tục (`+5 mẫu` kiểm chứng trong 10s sau thoát UI).

---

## 2. Kết quả `scripts\benchmark.ps1` (Cold-start & Steady-state cô lập, 15s)

| Hạng mục | `WattScope.BackgroundService.exe` (V2) | `WattScope.exe` (V2) |
|---|---:|---:|
| **Thời gian khởi động tới sẵn sàng IPC** | **`2.818,2 ms`** (live DB `~67 MB`: `3.830,9 ms`) | **`1.245,9 ms`** (live DB `~67 MB`: `1.575,9 ms`) |
| **CPU Avg / Max** | `0,563%` / `1,802%` | `0,214%` / `1,027%` |
| **Private Memory Avg / Max** | `54,78 MB` / `55,48 MB` | `92,13 MB` / `93,62 MB` |
| **Working Set Avg / Max** | `122,25 MB` / `123,28 MB` | `158,15 MB` / `160,25 MB` |
| **Disk Read / Write Avg** | `1,42 KB/s` / `42,60 KB/s` | `32,61 KB/s` / `0,11 KB/s` |
| **Kích thước DB mới sau 15s** | `288 KB` | — |

---

## 3. Hiệu năng Named Pipe IPC (`WattScope.Telemetry.v1`)

Đo 60 yêu cầu tuần tự trên V2 (`live_v2_results.json`) so với 20 yêu cầu trên V1 (`v1_benchmark.json`):

| Lệnh IPC | Payload | Phiên bản | Min (ms) | Avg (ms) | p50 (ms) | p95 (ms) | p99 (ms) | Max (ms) |
|---|---:|---|---:|---:|---:|---:|---:|---:|
| `GetLiveSnapshot` | ~`33,2 KB` | **V1** | `0,481` | `5,509` | `0,638` | `90,589` | `90,589` | `90,589` |
| `GetLiveSnapshot` | ~`33,2 KB` | **V2** | **`0,438`** | **`0,714`** | **`0,614`** | **`0,861`** | **`1,166`** | **`5,001`** |
| `GetServiceStatus` | ~`735 B` | **V1** | `0,193` | `0,323` | `0,275` | `0,629` | `0,629` | `0,629` |
| `GetServiceStatus` | ~`735 B` | **V2** | `0,203` | `0,327` | `0,331` | **`0,400`** | **`0,439`** | **`0,450`** |

- **Độ trễ trung bình `GetLiveSnapshot` giảm `87,0%`** (`5,509 ms → 0,714 ms`).
- **Đuôi trễ p95/p99 giảm ~`99%` / `98,7%`** (`90,589 ms → 0,861 ms` p95, `1,166 ms` p99, `5,001 ms` max) nhờ `NamedPipeIpcServer` chạy đa worker song song với `4` server instances (`PipeConstants.MaxServerInstances = 4`) và snapshot đọc từ cache bộ nhớ không block bởi SQLite.

---

## 4. Kiểm chứng nâng cấp & toàn vẹn dữ liệu SQLite (V1 → V2)

- **Bản sao lưu tự động trước nâng cấp:** `C:\Users\anhan\AppData\Local\WattScope\backups\pre_v2_launch_clean_20261219_224742\wattscope.db` (`66.531.328` bytes, `11.741` dòng `samples_raw`, `schema_migrations = 1`).
- **Sau khi chạy V2 Release (`schema_migrations = 2`):**
  - `samples_raw`: **`11.959`** (giữ trọn vẹn toàn bộ `11.741` mẫu V1 + mẫu mới thu thập)
  - `component_samples_raw`: **`155.548`**
  - `app_energy_samples`: **`119.700`**
  - `energy_gaps`: **`21`**
  - `rollups_minute`: **`268`** (đã tự động tổng hợp dữ liệu theo phút)
  - Kiểm chứng liên tục nền: đóng `MainWindow` 15s (`11.884 → 11.899`, `+15` mẫu); thoát hoàn toàn `WattScope.exe` 10s (`11.899 → 11.904`, `+5` mẫu).

---

## 5. Kích thước gói phát hành V2 (`dist/`, `2.0.0.0`) & Bộ kiểm thử

| Tệp phân phối | Kích thước | Phiên bản |
|---|---:|---|
| `dist\WattScope.exe` | `19.674.132 bytes` (`18,76 MB`) | `2.0.0.0` |
| `dist\WattScope.BackgroundService.exe` | `24.451.458 bytes` (`23,32 MB`) | `2.0.0.0` |
| `dist\WattScope-Portable.zip` | `10.160.213 bytes` (`9,69 MB`) | — |
| `dist\WattScopeSetup.exe` | `10.537.027 bytes` (`10,05 MB`) | `2.0.0.0` |

- Bộ kiểm thử tự động `dotnet test WattScope.sln -c Release`: **`111 / 111 Passed, 0 Failed, 0 Skipped`** (`0 Warning(s), 0 Error(s)`).
