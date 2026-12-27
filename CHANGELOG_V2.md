# WattScope V2.2.0 — Changelog (`CHANGELOG_V2.md`)

## Phiên bản `2.2.0` (Hybrid Native Rust Collector + WPF Liquid Glass UI)

1. **Viết lại hoàn toàn `WattScope.BackgroundService` bằng Rust (`src/WattScope.BackgroundService.Rs`):**
   - Xuất file đơn native x64 `WattScope.BackgroundService.exe` dung lượng chỉ **`2,15 MB`** (nhúng tĩnh SQLite3, không cần .NET runtime/GC/WMI COM khi chạy nền 24/7).
   - **Tương thích 100% plug-and-play với giao diện WPF `WattScope.exe` hiện tại** (giữ nguyên toàn bộ Liquid Glass V2, đóng UI là `0 MB` RAM): hỗ trợ đủ cả 16 lệnh IPC qua Named Pipe `\\.\pipe\WattScope.Telemetry.v1` (4 worker overlapped I/O + SDDL DACL chuẩn bảo mật), dùng chung trực tiếp file SQLite WAL `C:\ProgramData\WattScope\wattscope.db` và hỗ trợ đầy đủ Windows SCM Service (`WattScopeService`) cùng sự kiện nguồn `Suspend / Resume`.
2. **Đọc cảm biến phần cứng native không cần WMI COM:**
   - CPU RAPL & ACPI Power Meter qua Win32 PDH (`Energy Meter`, `Power Meter`, `PhysicalDisk`).
   - NVIDIA GPU qua nạp động `nvml.dll` (hỗ trợ cả `nvmlDeviceGetPowerUsage`, `nvmlDeviceGetSamples(NVML_TOTAL_POWER_SAMPLES)` cho GTX 1050 Ti/Pascal và mô hình giới hạn `u_eff`).
   - RAM & Bo mạch chủ qua bảng firmware SMBIOS (`GetSystemFirmwareTable('RSMB')` Type 2/3/17 + `GlobalMemoryStatusEx`), ổ cứng qua `DeviceIoControl(IOCTL_STORAGE_QUERY_PROPERTY)`, màn hình qua Registry EDID (hoạt động cả trong Session 0) kết hợp `dxva2.dll` DDC/CI.
   - Xác minh biểu giá bán lẻ EVNSPC trực tuyến bằng native `WinHTTP` (dùng SChannel sẵn có của Windows, không nhúng OpenSSL/rustls).
3. **Kết quả Benchmark thực tế (30 giây ổn định trên i5-11400F + GTX 1050 Ti + MSI MP223):**
   - **Working Set RAM:** `6,05 MB` trung bình (`6,46 MB` tối đa) — giảm **`92,6%`** so với bản .NET 8 v2.1.0 (`81,88 MB`) và giảm **`97,0%`** so với v2.0.0 (`199,05 MB`).
   - **Private Memory:** `22,60 MB` trung bình — giảm **`77,7%`** so với bản .NET 8 v2.1.0 (`101,36 MB`).
   - **CPU & IPC:** `0,278%` CPU trung bình; IPC RTT `p50 = 0,83 ms`, `p99 = 1,05 ms`; số Handle giảm từ `746 → 379`.
   - **Kiểm thử tự động:** `4 / 4` Rust unit tests + `117 / 117` C# xUnit tests PASSED (bao gồm `RustCollectorCompatibilityTests` kiểm chứng trực tiếp `IpcPipeClient` WPF ↔ Rust Collector ↔ `SqliteTelemetryDatabase`).
   - **Đóng gói gọn hơn:** `WattScopeSetup.exe` `8,19 MB`, `WattScope-Portable.zip` `7,83 MB`.

---

## Phiên bản `2.1.0` (Tối ưu RAM siêu nhẹ & Chống phình SQLite)

1. **Cấu hình .NET 8 Low-Memory GC tích hợp sẵn (`runtimeconfig.template.json`):**
   - Áp dụng trực tiếp cho cả `WattScope.BackgroundService` (`HeapHardLimit = 80 MB`) và `WattScope.UI` (`HeapHardLimit = 96 MB`) với `System.GC.Server = false`, `System.GC.ConserveMemory = 9`, `System.GC.RetainVM = false`. Tự động đóng gói vào cả bản cài đặt lẫn file đơn (`PublishSingleFile`), không cần script hay Scheduled Task bên ngoài.
2. **Tự động xả Working Set nội bộ (`WattScope.Core.Runtime.MemoryTrimmer`):**
   - Tích hợp `psapi.dll` `EmptyWorkingSet` (fallback `SetProcessWorkingSetSizeEx`) trực tiếp trong C#:
     - `WattScope.BackgroundService`: tự nén heap & xả Working Set ngay sau khi khởi động, mỗi 5 phút sau rollup/checkpoint, và nén sâu sau chu kỳ retention hàng giờ.
     - `WattScope.UI`: tự xả Working Set 2 nhịp sau khi đóng cửa sổ về khay hệ thống hoặc khởi động `--minimized` và định kỳ mỗi 5 phút ở trạng thái ẩn khay.
3. **Chống phình cơ sở dữ liệu SQLite & Giới hạn RAM cache (`SqliteTelemetryDatabase` + `MonitoringHostedService`):**
   - Giới hạn cache & WAL trong `ApplyPragmasAsync`: `PRAGMA cache_size=-2000` (~2 MB), `PRAGMA mmap_size=0`, `PRAGMA wal_autocheckpoint=1000` (~4 MB), `PRAGMA journal_size_limit=8388608` (8 MB) và `PRAGMA auto_vacuum=INCREMENTAL` cho DB mới.
   - Tự động dọn các dòng `component_samples_raw` đã tổng hợp xong vào `component_rollups_day` quá 1 giờ (triệt tiêu nguyên nhân chính khiến DB phình ~600 MB/tuần trong khi vẫn bảo toàn 100% lịch sử năng lượng theo ngày).
   - Gom mẫu `app_energy_samples` theo chu kỳ 15 giây (giảm 5x số dòng ghi đĩa, giữ nguyên 100% `EnergyWh` và vẫn cập nhật UI 3 giây/lần), chỉnh mặc định `AppRetentionDays = 3` (lịch sử theo ngày vẫn lưu dài hạn trong `app_rollups_day`).
   - Bổ sung `CompactDatabaseAsync` (`VACUUM` / `incremental_vacuum` + `PRAGMA wal_checkpoint(TRUNCATE)` + `PRAGMA shrink_memory`) tự chạy sau retention hàng giờ, `EnsureReadyForUiAsync` giúp UI mở nhanh mà không quét `PRAGMA integrity_check` toàn bộ DB lớn mỗi lần mở cửa sổ, và script nâng cấp + dọn DB cũ `scripts/upgrade-and-compact-db.ps1` (`116 / 116` automated tests passed).

---

## Phiên bản `2.0.0` (Minimal Liquid Glass Edition)

**Phiên bản gốc V2:** `2.0.0` (nâng cấp từ V1 baseline commit `e27d0d97237920e9255f2981a4360a8e620db873`)  
**Chủ đề thiết kế:** Minimal Liquid Glass Edition (Dark-first + Light Mode đạt WCAG AA, tiếng Việt mặc định `vi-VN`, hỗ trợ chuyển `en-US`)

---

## Tóm tắt nâng cấp cốt lõi

1. **Tái cấu trúc kiến trúc điều hướng (14 tab → 5 trang chính + chế độ Cơ bản / Nâng cao):**
   - Hợp nhất toàn bộ 14 trang rời rạc của V1 thành **5 trang chính** trong sidebar cố định: `Tổng quan`, `Thiết bị`, `Lịch sử`, `Tiền điện`, `Cài đặt`.
   - Thêm bộ chuyển **Cơ bản / Nâng cao** (`IsAdvancedMode`) trên thanh trên cùng để giữ giao diện gọn cho người dùng phổ thông và chỉ mở rộng chi tiết kỹ thuật (`Watts per Process`, `Chẩn đoán cảm biến`, thông số `Smart Meter` MQTT/HTTP/Modbus, kiểm toán toàn vẹn DB & xuất CSV/JSON) khi cần.

2. **Minimal Liquid Glass UI & Sửa toàn bộ lỗi tương phản Light/Dark:**
   - Sửa lỗi nghiêm trọng trên `ComboBox`, `DatePicker`, `Calendar`, `ContextMenu`, `Popup`, `ScrollBar`: toàn bộ dropdown/popup đọc rõ 100% trong cả **Dark Mode** (`#151D28` / `#F3F6FA`) và **Light Mode** (`#FFFFFF` / `#0F172A`), thêm vòng focus bàn phím `FocusVisualStyle` và điều hướng `Up/Down/Enter/Escape/Tab`.
   - Sửa thứ tự `MergedDictionaries` trong `ThemeService` và `LocalizationService` để `Controls.xaml`/`Styles.xaml` luôn ánh xạ đúng bộ màu/ngôn ngữ mới nhất thay vì bị resource preload trong `App.xaml` đè ngược; thêm `AccentTextBrush` và `WarningTextBrush` đạt tương phản WCAG AA ở Light Mode.
   - Bổ sung biểu đồ tự vẽ `InteractivePowerChart` (hover tooltip theo con trỏ, vạch ngưỡng rỗng cho khoảng tắt máy/mất dữ liệu không nội suy sai, đổi đơn vị `W / kWh / đ`), **Mini Monitor** nổi gọn (hỗ trợ cả Dark & Light, nút `Ghim / Khóa` bản địa hóa), `Calendar` Dark/Light Liquid Glass cho `DatePicker`, icon vector Sun/Moon không cắt viền, và **First-Run Wizard 3 bước** (`FirstRunWindow`).
   - Sửa hiển thị `Simple Mode` trên trang `Thiết bị` (`CPU` / tên GPU gọn, ẩn hậu tố kỹ thuật `(RAPL_0_PKG)` / `(GPU Board)`), đồng bộ `Chi tiết ngày đã chọn` trên `Lịch sử` khớp tổng kWh/đ cả ngày, thanh tiến trình ngân sách `ProgressBar` đổi màu theo ngưỡng cảnh báo, và bổ sung cụm nút điều khiển vòng đời (`Đóng giao diện`, `Thoát hoàn toàn UI`, `Dừng giám sát`) ngay trong `Cài đặt → Chung`.
   - Hỗ trợ **Mica/Acrylic** qua `DwmSetWindowAttribute` trên Windows 11 kèm cơ chế tự giảm hiệu ứng khi chơi game toàn màn hình (`FullscreenGameDetector`) hoặc bật `Reduce Motion`.

3. **Chính xác hóa đo lường & Dự báo (Measurement & Analytics):**
   - **NVIDIA GTX 1050 Ti / Pascal (`NvmlGpuProvider`):** bổ sung truy vấn `nvmlDeviceGetSamples(NVML_TOTAL_POWER_SAMPLES)` khi `nvmlDeviceGetPowerUsage` trả về `NotSupported`, đọc thực tế ~`37–46 W` (`HardwareReported`, sai số `±5%`) trước khi dùng ước lượng phụ tải/xung nhịp `u_eff`.
   - **Màn hình MSI MP223 (`MonitorProfileCatalog` + `DdcCiMonitorProvider`):** chỉnh dải công suất từ `10–38 W` xuống `8,5–22 W` (`0,5 W` standby) phù hợp panel VA 21,45" tiêu thụ thực tế.
   - **PSU mặc định (`PsuEfficiencyModel`):** đổi mặc định chưa hiệu chỉnh từ `550W 80 PLUS Bronze` (~82–85%) sang `Generic 450W` (~72% hiệu suất), gắn nhãn cảnh báo `"Chưa hiệu chỉnh"` rõ ràng trên UI (`Settings` & banner).
   - **Dự báo cuối tháng (`EnergyForecasterAndSimulator`):** đổi từ chia theo ngày dương lịch (`19/31`) sang trung bình theo **số ngày thực tế có dữ liệu** (`ActiveDaysObserved`), và hiển thị `"Đang thu thập dữ liệu. Cần ít nhất 24 giờ hoặc 2 ngày có dữ liệu thực tế..."` khi chưa đủ mẫu.

4. **Tối ưu hiệu năng nền, Named Pipe IPC & SQLite Rollup:**
   - **SQLite Schema v2 (`SchemaMigrations`):** thêm bảng tổng hợp `rollups_minute`, `rollups_hour`, `rollups_day` cùng chỉ mục thời gian và tự động sao lưu trước khi nâng cấp DB V1 (`backups\`). Giữ nguyên `100%` dữ liệu `samples_raw`, `component_samples_raw`, `app_energy_samples`, `energy_gaps`.
   - **Dịch vụ nền độc lập & giải phóng UI RAM:** tách vòng polling sang `AppStateStore` chỉ chạy khi có cửa sổ UI mở; đóng cửa sổ chính (`"Đóng giao diện"`) đưa `WattScope.exe` về trạng thái Tray `0%` CPU / `0 KB/s` disk I/O, còn `"Thoát hoàn toàn UI (giữ dịch vụ nền)"` giải phóng toàn bộ ~`196 MB` RAM UI trong khi `WattScope.BackgroundService.exe` tiếp tục ghi mẫu đều đặn.
   - **Named Pipe IPC (`NamedPipeIpcServer`):** cấu hình `PipeConstants.MaxServerInstances = 4` với DACL kế thừa cho user hiện tại trên UserMode pipe, xử lý đa worker song song — giảm IPC RTT `GetLiveSnapshot` trung bình từ `5,509 ms` (V1, max `90,589 ms`) xuống `0,714 ms` (V2, p95 `0,861 ms`, max `5,001 ms`).
   - **Giảm Disk Read I/O nền:** `WattScope.BackgroundService.exe` giảm từ `2.160,33 KB/s` (V1) xuống `0,11–1,42 KB/s` (V2).

5. **Bản địa hóa, Biểu giá EVNSPC, Installer & Đóng gói `2.0.0`:**
   - Chuẩn hóa `238` khóa tài nguyên `Strings.vi-VN.xaml` ↔ `Strings.en-US.xaml` (`0` khóa thiếu/lệch), định dạng tiền tệ `đ`, dấu phẩy thập phân `,`, ngày `dd/MM/yyyy` nhất quán.
   - **Sửa lỗi P0 phân tích biểu giá EVNSPC (`TariffHtmlParser` & `AppStateStore`):** phân biệt chính xác khối `Giá bán lẻ điện cho sinh hoạt` (`1.901 / 2.289 / 2.894 / 3.456 / 3.844 đ/kWh`) với khối bán buôn nông thôn `Giá bán điện cho mục đích sinh hoạt` (`1.582 / ... đ/kWh`), gia cố parser cho HTML thuần / dữ liệu mã hóa entity, kết hợp `tiersByNum.TryAdd(...)` (first-match-wins) để không bị bảng phụ ghi đè; đồng bộ trạng thái biểu giá đang hoạt động trên `AppStateStore` ngay khi kiểm tra hoặc nạp manifest biểu giá.
   - **Tinh chỉnh UI tiếng Việt (`BillingPageView` & `DevicesViewModel`):** bổ sung `xml:space="preserve"` cho các tiền tố metadata và hiển thị `TariffMetadataText` (`Hiệu lực: 01/11/2026 · VAT: 8% · Nguồn: cskh.evnspc.vn`) có khoảng trắng chuẩn xác khi đổi ngôn ngữ; bản địa hóa mục `"PSU-Powered USB/HID Peripherals"` thành `"Thiết bị USB/HID dùng nguồn PC"` ở chế độ `Cơ bản` (`vi-VN`), giữ nguyên tên gốc ở `en-US` và đầy đủ chi tiết ở chế độ `Nâng cao`.
   - Bổ sung `--minimized` cho auto-start Registry (`HKCU\...\Run\WattScope`), cấu hình Windows Service SCM auto-recovery (`sc.exe failure WattScopeService reset= 86400 actions= restart/5000/restart/10000/restart/30000`), xử lý dừng service sạch (`sc.exe stop` + chờ `STOPPED`) và cập nhật đường dẫn nâng cấp (`sc.exe config` khi service đã tồn tại) trong `InstallEngine.cs`, cùng giao diện Installer V2 (`WattScopeSetup.exe`) đồng bộ Minimal Liquid Glass (`115 / 115` automated tests passed).
