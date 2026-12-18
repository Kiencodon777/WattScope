# USER_GUIDE.md — Hướng dẫn Sử dụng WattScope – PC Energy Monitor

**WattScope** là ứng dụng Windows 10/11 64-bit giám sát công suất điện thời gian thực, tích phân điện năng kWh, tính tiền điện theo biểu giá Việt Nam (EVN), và quản lý lịch sử tiêu thụ hoàn toàn cục bộ (local-first).

---

## 1. Khởi động, Dịch vụ Nền & Khay Hệ thống (System Tray)

- Khi mở `WattScope.exe`, giao diện UI tự động kiểm tra trạng thái dịch vụ nền `WattScopeService` và mutex `Global\WattScope.BackgroundHost.Mutex` trước khi khởi chạy `WattScope.BackgroundService.exe --user-mode` (nếu dịch vụ nền chưa chạy). Nhờ vậy không bao giờ xảy ra xung đột ghi SQLite hoặc Named Pipe `WattScope.Telemetry.v1`.
- **System Tray (`H.NotifyIcon.Wpf`):** Di chuột vào biểu tượng tia chớp xanh ngọc trên khay hệ thống để xem nhanh `P_Total (W)`, sản lượng hôm nay (`kWh`) và tiền điện hôm nay (`VNĐ`).
  - Nhấp đúp: Mở / đưa cửa sổ chính lên trước.
  - Chuột phải: **Hiện / Ẩn WattScope**, **Bật / Tắt Mini Monitor**, đổi nhanh **Chu kỳ lấy mẫu (`Ms500` / `Sec1` / `Sec2` / `Sec5` / `Adaptive` / `LowPower`)**, hoặc **Thoát WattScope UI**.
- Đóng cửa sổ chính mặc định sẽ thu nhỏ về khay hệ thống khi bật **Minimize to System Tray**.

---

## 2. Giao diện Liquid Glass, Chủ đề & Ngôn ngữ

- **Chủ đề (Theme):** Hỗ trợ **Dark Mode** mặc định (`#0B0F14` + thẻ kính mờ `#131A22CC` + xanh ngọc `#10B981`/`#14B8A6`), **Light Mode**, và **System** (tự đồng bộ Registry Windows `AppsUseLightTheme`). Có thể đổi nhanh bằng nút `☀ / ☾` trên thanh tiêu đề hoặc trong trang **Cài đặt**.
- **Windows 11 Mica Backdrop:** Tùy chọn bật hiệu ứng Mica của Windows 11 qua `DwmSetWindowAttribute` (tự động fallback an toàn trên Windows 10).
- **Ngôn ngữ động (`vi-VN` / `en-US`):** Chuyển đổi tức thời giữa Tiếng Việt (mặc định) và Tiếng Anh qua nút `VI / EN` hoặc trong **Cài đặt**.
- **Reduce Motion & Game Mode:** Bật **Automatically Reduce Effects During Fullscreen 3D / Games** để WattScope tự động phát hiện game/ứng dụng toàn màn hình (`SHQueryUserNotificationState` + kích thước cửa sổ) và giảm hiệu ứng nhằm tối ưu FPS và RAM.

---

## 3. Mini Monitor Luôn Nổi (`MiniMonitorWindow`)

Bấm nút **Mini Monitor** trên thanh trên cùng hoặc từ menu khay hệ thống để mở thanh nổi gọn nhẹ:
- Hiển thị tức thời: Tổng công suất (`P_Total`), công suất PC (`P_PC_AC` & `P_DC`), điện năng hôm nay (`kWh`), tiền điện hôm nay (`VNĐ`), và bậc thang EVN hiện tại.
- Kéo thả tự do trên màn hình, dùng nút **Lock** để khóa vị trí, thanh trượt **Opacity** (`35% – 100%`) để chỉnh độ mờ, nút `↗` để mở lại cửa sổ chính, và `×` để ẩn.

---

## 4. Hướng dẫn 14 Trang Chức năng (Sidebar)

1. **Tổng quan (`Dashboard`):**
   - Hiển thị 6 chỉ số KPI trực tiếp: `P_Total`, `P_PC_AC`, `P_DC`, `P_PSU_Loss`, `P_Monitors`, `P_External` kèm huy hiệu độ tin cậy (`ExternalMeasured`, `HardwareReported`, `Estimated`, `UserConfigured`, `Unavailable`) và biên sai số (`±%`).
   - Thanh tiến độ bậc thang EVN hiện tại, tốc độ tiêu thụ theo giờ (`VNĐ/h`), biểu đồ trực tiếp tương tác, danh sách linh kiện và top ứng dụng.
   - Luôn hiển thị cảnh báo trung thực nếu biểu giá EVN đang dùng bản tham chiếu nội bộ (`NOT VERIFIED`) hoặc PSU chưa được hiệu chỉnh.
2. **Linh kiện (`Components`):**
   - Bảng chi tiết từng cảm biến (`DeviceId`, `Provider`, `PowerWatts`, `MeasurementScope`, `MeasurementType`, `Confidence`, `SampleAge`, `Status`). Cảm biến lỗi/ngủ hiển thị `—`, tuyệt đối không tự gán `0 W`.
   - Quản lý thêm/sửa/xóa cấu hình **Màn hình (DDC/CI)** (`MinWatts`, `MaxWatts`, `UseDdcCi`) và **Thiết bị ngoài** (UPS, router, NAS, loa ngoài).
3. **Luồng công suất (`PowerFlow`):**
   - Sơ đồ quy đổi `P_DC -> PSU η(L) -> P_PC_AC + Màn hình + Thiết bị ngoài = P_Total`.
   - Biểu đồ đường cong hiệu suất PSU tương tác (`PsuCurveChart`), chọn hạng 80 PLUS / công suất định mức PSU, chuyển đổi 3 chế độ (`SoftwareEstimation`, `HardwareMeasurement`, `HybridCalibration`), và trình kiểm tra khử trùng lặp miền đo (`ExcludedSensorIds`, `DeduplicationNotes`).
4. **Ứng dụng (`Applications`):**
   - Phân bổ công suất & Wh theo tiến trình (`CPU 55% / GPU 30% / Disk 10% / RAM 5%`), tách riêng **`SystemBackground`** và **`Unallocated`** để đảm bảo bảo toàn tổng `P_PC_AC`.
   - Tuân thủ quyền riêng tư: chỉ đọc CPU/GPU/Disk/RAM, không thu thập tiêu đề cửa sổ, phím bấm hay lịch sử web.
5. **Biểu đồ lịch sử (`Timeline`):**
   - Chọn nhanh `1h / 24h / 7d / 30d / 1y` hoặc ngày tùy chỉnh cùng độ phân giải (`Raw`, `Minute`, `Hour`, `Day`).
   - Hỗ trợ **cuộn chuột để phóng to/thu nhỏ**, **kéo chuột trái để trượt thời gian**, **nhấp đúp để đặt lại zoom**, **tooltip chữ thập** theo múi giờ `Asia/Ho_Chi_Minh`, và hiển thị vùng tô màu **`EnergyGapRecord`** (Sleep/Shutdown/Crash/Disconnect).
6. **Tiền điện & Hóa đơn (`Billing`):**
   - Chọn chế độ tính tiền (`EvnProgressive`, `HouseholdIncremental`, `FixedRate`, `AverageReference`), nhập sản lượng nền hộ gia đình (`BaseHouseholdMonthlyKwh`), ngày chốt công tơ (`1..28`), và tùy chọn VAT.
   - Hiển thị bảng 5 bậc thang EVN (`1,901..3,844 đ/kWh`), bảng phân bổ chi phí từng ngày khớp tuyệt đối tổng kỳ (`0 VNĐ` sai số), và bảng so sánh các phương pháp tính.
7. **Biểu giá EVN (`TariffManager`):**
   - Xem biểu giá đang áp dụng, URL nguồn, mã kiểm tra `SHA-256`, ngày hiệu lực, và danh sách biểu giá lịch sử.
   - Hiển thị rõ nhãn **`NOT VERIFIED`** nếu bản tham chiếu nội bộ chưa được xác minh HTTPS trực tuyến; hỗ trợ kiểm tra cập nhật thủ công từ nguồn chính thức (`evn.com.vn`, `moit.gov.vn`, `chinhphu.vn`) hoặc nạp tệp manifest JSON có SHA-256 khi offline.
8. **Dự báo & Mô phỏng (`ForecastSimulator`):**
   - Dự báo sản lượng & tiền điện cuối kỳ + cả năm theo xu hướng tiêu thụ thực tế.
   - Công cụ mô phỏng giả định (*What-If*): thử thay đổi công suất (`+/- W`), số giờ/ngày, số ngày/tháng, sản lượng nền hộ gia đình hoặc giá cố định để xem ngay chi phí tăng/giảm hàng tháng & hàng năm.
9. **Ổ cắm thông minh (`SmartMeters`):**
   - Cấu hình `MqttGeneric`, `HomeAssistant`, `ShellyGen2`, `Tapo`, `EspHome`, `UsbHidUps`, `DigitalPsu`; phân biệt công suất thực `W`, công suất biểu kiến `VA`, và hệ số công suất `PF`.
   - Mật khẩu / Token được gửi qua Named Pipe nội bộ để mã hóa bằng Windows Credential Manager hoặc DPAPI `LocalMachine`, không lưu plaintext trong bảng cấu hình.
10. **Hiệu chỉnh (`Calibration`):**
    - Thu thập cặp mẫu **Công suất AC đo ngoài** vs **Ước tính nội bộ** theo nhóm tác vụ (`Idle`, `Light`, `Work`, `Gaming`, `Render`, `Custom`), tính đường cong hiệu suất PSU thực tế và hệ số hiệu chỉnh theo tải.
11. **Phân tích thông minh (`Insights`):**
    - Hiển thị trạng thái tải hiện tại (`Idle`, `BrowsingOrOffice`, `GamingOr3D`, `RenderingOrCompute`, `SleepOrStandby`) và các gợi ý tiết kiệm điện ước tính (`kWh/tháng`, `VNĐ/tháng`).
    - **Cơ chế chỉ đọc:** WattScope không bao giờ tự thay đổi BIOS, điện áp, Windows Power Plan hay đóng tiến trình của người dùng.
12. **Ngân sách & Cảnh báo (`BudgetsAlerts`):**
    - Đặt hạn mức ngân sách tháng (`kWh` / `VNĐ`, cảnh báo 80% & 100%), ngưỡng công suất đột biến (`W` trong `N` giây), thời gian ân hạn mất cảm biến, thời gian chống spam (`CooldownMinutes`), và thử thông báo toast/tray.
13. **Chẩn đoán & Xuất (`Diagnostics`):**
    - Xem **Sensor Capability Matrix**, chế độ dịch vụ (`WindowsService` / `UserMode` / `Portable`), độ trễ IPC, kích thước SQLite, chạy `PRAGMA integrity_check`, sao lưu nóng (**Hot Backup**) và khôi phục (**Restore**).
    - **Trung tâm Xuất Báo cáo:** Xuất dữ liệu theo khoảng ngày tùy chọn ra **CSV (UTF-8 BOM)**, **JSON**, **Excel (.xlsx)**, hoặc **PDF** (hỗ trợ đầy đủ dấu tiếng Việt và `VNĐ`).
14. **Cài đặt (`Settings`):**
    - Điều chỉnh chu kỳ lấy mẫu (`500ms`, `1s`, `2s`, `5s`, `Adaptive`, `LowPower`), giao diện, ngôn ngữ, chế độ giảm hiệu ứng khi chơi game, thu nhỏ xuống khay, và chính sách lưu trữ dữ liệu (`Raw` 7 ngày, `Minute` 90 ngày, `Hour` 730 ngày, `App` 30 ngày).
