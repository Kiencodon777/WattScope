# Đánh giá tính năng WattScope V2 (`FEATURE_REVIEW_V2.md`)

Tài liệu phân loại toàn bộ tính năng có mặt trong WattScope V1 & V2 theo đúng 6 nhóm: **Essential**, **Useful**, **Advanced**, **Redundant**, **Broken**, **Unimplemented**.

---

## 1. Essential (Cốt lõi — Bắt buộc có)

| Tính năng | Vị trí trên V2 | Ghi chú kiểm chứng |
|---|---|---|
| **Đo công suất tức thì & phân tách PC (DC / PSU Loss / Monitor / Tổng AC)** | `Tổng quan`, `Thiết bị` | Đo thực tế CPU RAPL (`30–70 W`), GPU NVML (`37–46 W`), Monitor DDC/CI (`22 W`), PSU `Generic 450W`. |
| **Ghi nền liên tục tách rời UI (`WattScope.BackgroundService`)** | `BackgroundService` (`--user-mode` / Windows Service) | Xác minh `samples_raw` vẫn tăng đều khi đóng cửa sổ UI (`+15` mẫu / 15s) và khi thoát hẳn `WattScope.exe` (`+5` mẫu / 10s). |
| **Tính điện năng tiêu thụ thực tế theo kWh & tiền điện EVN 5 bậc + VAT 8%** | `Tổng quan`, `Tiền điện` | Tích phân hình thang giữ nguyên khoảng tắt máy (`energy_gaps`), không nội suy sai trong lúc PC nghỉ. |
| **Cấu hình PSU & Nhãn trung thực nguồn đo (`Cảm biến phần cứng` / `Ước tính` / `Chưa hiệu chỉnh`)** | `Thiết bị`, `Cài đặt` | Mặc định an toàn `Generic 450W` (~72%) thay vì giả định `550W Bronze`; người dùng thấy ngay độ tin cậy từng mục. |
| **Biểu đồ công suất Trực tiếp / Hôm nay / 7 ngày / Tháng này** | `Tổng quan`, `Lịch sử` | `InteractivePowerChart` có hover tooltip và vùng đánh dấu khoảng nghỉ rõ ràng (`history_dark.png`). |
| **Đóng giao diện giảm tải / Thoát hoàn toàn UI giữ dịch vụ nền / Dừng giám sát** | `Cài đặt` + Tray `ContextMenu` | Đã kiểm chứng qua IPC & SQLite: giảm UI CPU về `0%` khi ẩn, và `0 MB` RAM khi thoát UI hoàn toàn. |

---

## 2. Useful (Hữu ích — Nâng trải nghiệm hàng ngày)

| Tính năng | Vị trí trên V2 | Ghi chú kiểm chứng |
|---|---|---|
| **Mini Monitor nổi (Always-on-top widget)** | Nút `Mini Monitor` trên thanh tiêu đề | Hỗ trợ Dark & Light Mode, nút `Ghim / Khóa` và `Độ mờ` bản địa hóa đầy đủ (`minimonitor_dark.png`, `minimonitor_light.png`). |
| **Dự báo cuối tháng thông minh & Ngân sách tháng** | `Tổng quan`, `Tiền điện` | Cảnh báo 80% / 100% ngân sách với thanh tiến trình đổi màu theo ngưỡng; hiển thị `"Đang thu thập dữ liệu."` thay vì con số ảo khi `< 2 ngày` dữ liệu. |
| **Chuyển nhanh Cơ bản / Nâng cao, `VI / EN`, `Dark / Light`** | Thanh trên cùng (`Top Bar`) | Hỗ trợ người dùng mới lẫn nâng cao ngay trên 1 thanh thao tác mà không cần đổi trang. |
| **Cập nhật & xác minh biểu giá EVN `2892/QĐ-BCT` từ web chính thức** | `Tiền điện` → `Kiểm tra biểu giá EVN mới nhất` | Kiểm chứng trực tiếp thành công với `cskh.evnspc.vn` (SHA-256 verified, hiệu lực `01/11/2026`). |
| **First-Run Wizard 3 bước** | `FirstRunWindow` (lần chạy đầu cài mới) | Chọn ngôn ngữ, PSU, chế độ chạy; đã test trên bản portable cô lập (`firstrun_step1..3.png`). |
| **Chế độ tiền điện Phòng trọ / Giá cố định & Tự giảm hiệu ứng khi chơi game toàn màn hình** | `Tiền điện`, `Cài đặt` | Cho phép nhập đơn giá kWh cố định của chủ trọ và tự hạ chuyển động DWM khi full-screen gaming. |

---

## 3. Advanced (Chuyên sâu — Ẩn gọn trong `Chế độ Nâng cao`)

| Tính năng | Vị trí trên V2 | Ghi chú kiểm chứng |
|---|---|---|
| **Công suất ước tính theo ứng dụng (`Watts per Process`)** | `Thiết bị` (khi bật `Nâng cao`) | Phân bổ công suất từ CPU/GPU/Disk activity; vẫn cần hiểu đây là **ước tính tương đối** giữa các tiến trình. |
| **Chẩn đoán & khả năng cung cấp cảm biến (`Capabilities / Sensor Diagnostics`)** | `Cài đặt` → `Nâng cao` | Hiện chi tiết lý do sensor hoạt động hay bị vô hiệu (ví dụ LHM MSR cần quyền Admin/Service). |
| **Đấu nối đồng hồ thông minh (`Smart Meter`: MQTT / HTTP JSON / Modbus / Smart Plug)** | `Cài đặt` → `Thiết bị đo điện` | Đã kiểm tra parser & UI form (`dropdown_settings_smartmeter_dark.png`); **phần kết nối phần cứng thật chưa kiểm chứng** do không có thiết bị vật lý. |
| **Kiểm toán & bảo trì dữ liệu (`Database Integrity`, `Rollups`, xuất CSV/JSON, hiệu chuẩn)** | `Cài đặt` → `Nâng cao`, `Lịch sử` | Đọc `schema_migrations = 2`, `rollups_minute = 268`, kiểm tra `energy_gaps`; hỗ trợ xuất báo cáo từ dữ liệu đã thu thập. |
| **Mô phỏng What-If (thay đổi công suất / giờ dùng)** | `Tiền điện` (cuối trang) | Tính nhanh chi phí tăng/giảm khi nâng GPU hoặc đổi thời gian sử dụng mỗi ngày. |

---

## 4. Redundant (Dư thừa trên V1 → Đã hợp nhất / loại bỏ trong V2)

| Tính năng V1 dư thừa | Xử lý trong V2 | Lý do |
|---|---|---|
| **14 trang tách rời trên Sidebar** (`Gaps`, `Forecast`, `Simulator`, `Insights`, `Diagnostics`, `Reports`, `Hardware & Calibration`, `About`, ...) | Gộp vào **5 trang** + toggle `Cơ bản / Nâng cao` | Giảm chuyển trang thừa, xóa thẻ lặp KPI giống nhau ở nhiều màn hình. |
| **Hiển thị nhiều thẻ chẩn đoán kỹ thuật thô cho người dùng phổ thông** (`IPC RTT`, `CorrelationId`, `Capabilities` dài ở màn chính) | Gom vào badge trạng thái gọn + `Nâng cao` | Màn chính chỉ giữ thông số điện, tiền và độ tin cậy dễ hiểu. |
| **Đồng thời polling UI khi cửa sổ đang ẩn xuống Tray** | Tắt polling trong `AppStateStore` khi `MainWindow` đóng | V1 giữ timer polling và tốn ~`25,86 KB/s` disk read + `0,60%` CPU ngay cả khi ẩn. |

---

## 5. Broken (Từng hỏng ở V1 → Trạng thái sau V2)

| Vấn đề V1 | Tình trạng trong V2 | Ghi chú kỹ thuật |
|---|---|---|
| **ComboBox nền trắng chữ trắng trong Dark Mode** | **Đã sửa triệt để** | Viết lại `ControlTemplate` + `ItemContainerStyle` cho `ComboBox` và `ContextMenu` trong `Controls.xaml`. |
| **Tray `NotifyIcon` biến mất không mở lại được + mở lần 2 báo lỗi `MessageBox`** | **Đã sửa** | `EventWaitHandle` kích hoạt lại cửa sổ chính ngay khi chạy lại `WattScope.exe`; Tray menu ổn định. |
| **GPU GTX 1050 Ti không đọc được công suất NVML (`nvmlDeviceGetPowerUsage` NotSupported)** | **Đã sửa** | Bổ sung `nvmlDeviceGetSamples(NVML_TOTAL_POWER_SAMPLES)` trong `NvmlGpuProvider`, đọc trực tiếp `37–46 W` trên GTX 1050 Ti. |
| **IPC pipe `WattScope.Telemetry.v1` lỗi hoặc kẹt tới `>90 ms` khi đọc đồng thời** | **Đã sửa** | `NamedPipeIpcServer` dùng `4` server instances (`PipeConstants.MaxServerInstances = 4`) + `PipeSecurity` kế thừa DACL cho user hiện tại; RTT p95 đạt `0,861 ms`. |
| **Đọc lại DB lặp lại gây `2.160 KB/s` Disk Read I/O nền** | **Đã sửa** | Cache tổng hợp + `rollups_minute` giảm Disk Read của `BackgroundService` xuống `0,11–1,42 KB/s` (giảm >99,9%). |
| **Popup `Calendar` trắng Aero2 & cắt viền glyph `☾` (từng tồn tại ở bản đầu)** | **Đã sửa** | Bổ sung Dark Liquid Glass `Calendar` style (`datepicker_calendar_dark.png`) và icon vector Sun/Moon không cắt viền (`overview_dark.png`, `overview_light.png`). |

---

## 6. Unimplemented / Chưa kiểm chứng phần cứng (Không có trong môi trường test)

| Hạng mục | Trạng thái | Ghi chú trung thực |
|---|---|---|
| **Đo đối chiếu trực tiếp bằng đồng hồ AC vật lý (Kill-A-Watt / Smart Plug)** | **NOT VERIFIED** | Chưa có thiết bị đo kẹp tường vật lý để hiệu chỉnh hệ số PSU ngoài đường cong mặc định. |
| **Provider GPU AMD (`AdlxGpuProvider`) & Intel Arc (`IntelGpuProvider`)** | **NOT VERIFIED (runtime)** | Máy kiểm thử chỉ có NVIDIA GTX 1050 Ti + CPU Intel không có iGPU (`i5-11400F`); mã nguồn có unit test cấu trúc nhưng chưa test silicon thực tế. |
| **Kết nối thực tế `Smart Meter` (MQTT / HTTP JSON / Shelly / Tapo / ESPHome / UPS HID / Digital PSU)** | **NOT VERIFIED (live device)** | Chưa có thiết bị vật lý tại máy test; mới kiểm thử parser & UI cấu hình. |
| **Cài đặt Windows Service chạy Session 0 (`LocalSystem`) & LHM MSR/SuperIO qua reboot** | **NOT VERIFIED (admin reboot)** | Đã kiểm chứng logic sinh lệnh `sc.exe create/failure` & biên dịch `WattScope.Installer.exe`, chưa cài đặt quyền Admin + khởi động lại máy thực tế. |
| **Hiển thị vật lý trên màn hình `2560×1440` và OS DPI relogin `125% / 150% / 200%`** | **NOT VERIFIED (physical panel)** | Màn hình vật lý giới hạn ở `1920×1080 @ 100%`; đã kiểm chứng đa kích thước cửa sổ (`1280×720`, `1366×768`, `1920×1032`) và `AllV2ViewsAndWindows_InitializeComponentAndMeasure`. |
