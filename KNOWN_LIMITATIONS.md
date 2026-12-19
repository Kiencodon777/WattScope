# Giới hạn đã biết & Hạng mục chưa kiểm chứng (`KNOWN_LIMITATIONS.md`)

Tài liệu liệt kê trung thực các giới hạn kỹ thuật của WattScope V2.0.0 và những hạng mục **chưa thể kiểm chứng phần cứng/quyền hệ thống thực tế (`NOT VERIFIED`)** trong phạm vi môi trường thử nghiệm hiện tại.

---

## 1. Hạng mục chưa kiểm chứng thực tế (`NOT VERIFIED`)

| Hạng mục | Trạng thái | Nguyên nhân & Cách kiểm chứng khi có điều kiện |
|---|---|---|
| **Sai số tổng công suất AC so với đồng hồ ổ cắm thật (Kill-A-Watt / Smart Plug)** | **NOT VERIFIED** | Không có wattmeter vật lý tại bàn đo. Đường cong PSU mặc định `Generic 450W` (~72% hiệu suất) chỉ là mốc an toàn; sai số thực tế phụ thuộc từng model PSU (`±10–15%`). Người dùng nên chọn đúng chuẩn PSU (`Bronze / Gold / Custom`) hoặc hiệu chỉnh bằng đồng hồ đo ổ cắm. |
| **Provider GPU AMD (`AdlxGpuProvider`) & Intel Arc (`IntelGpuProvider`)** | **NOT VERIFIED (runtime)** | Máy kiểm thử gắn NVIDIA GTX 1050 Ti + CPU Intel i5-11400F (không có iGPU). Mới xác minh biên dịch và cấu trúc unit test; chưa chạy thực tế trên phần cứng AMD Radeon hoặc Intel Arc. |
| **Cảm biến nâng cao `LibreHardwareMonitor` (MSR / SuperIO điện áp, quạt bo mạch)** | **NOT VERIFIED (live Service)** | Phiên chạy kiểm chứng dùng `--user-mode` (Medium IL, không có quyền Admin). Chế độ `Windows Service (LocalSystem)` mở quyền WinRing0 nhưng cần cài đặt qua `WattScopeSetup.exe` với quyền Administrator. |
| **Cài đặt `WattScopeService` & tự phục hồi qua khởi động lại Windows (Session 0)** | **NOT VERIFIED (reboot)** | Đã kiểm chứng mã nguồn `InstallEngine.cs` sinh lệnh `sc.exe create` và `sc.exe failure WattScopeService reset= 86400 actions= restart/5000/restart/10000/restart/30000`, chưa chạy cài đặt quyền Admin kèm reboot thật. |
| **Kết nối phần cứng `Smart Meter` (MQTT / HTTP JSON / Shelly / Tapo / ESPHome / Modbus / UPS HID / Digital PSU)** | **NOT VERIFIED (device)** | Chưa có thiết bị thật trên mạng LAN/USB; mới kiểm tra giao diện cấu hình (`dropdown_settings_smartmeter_dark.png`) và unit test logic phân tích dữ liệu. |
| **Màn hình vật lý `2560×1440` & OS DPI relogin `125% / 150% / 200%`** | **NOT VERIFIED (physical)** | Màn hình vật lý tại máy đo giới hạn `1920×1080 @ 100% DPI`. Đã kiểm tra kích thước cửa sổ tương đương (`1280×720`, `1366×768`, `1920×1032`) và `AllV2ViewsAndWindows_InitializeComponentAndMeasure`. |

---

## 2. Giới hạn kỹ thuật đã biết trong V2.0.0

1. **RAM khi chỉ đóng cửa sổ chính (`Đóng giao diện` về Tray) vs `Thoát hoàn toàn UI`:**
   - Khi đóng `MainWindow`, toàn bộ polling IPC và cây giao diện chính được giải phóng giúp CPU và Disk I/O của `WattScope.exe` về **`0%` và `0 KB/s`**, nhưng bản thân tiến trình .NET/WPF giữ icon khay hệ thống vẫn chiếm ~`196 MB` Working Set (`117 MB` Private).
   - Muốn RAM giao diện về **`0 MB`**, cần dùng nút **`Thoát hoàn toàn UI (giữ dịch vụ nền)`** trong `Cài đặt` hoặc trên menu Tray.
2. **Ước tính công suất theo ứng dụng (`Watts per Process`):**
   - Hệ điều hành Windows không đo trực tiếp số Watt cho từng tiến trình; WattScope phân bổ tổng công suất CPU/GPU/Disk theo tỷ lệ tài nguyên sử dụng tương đối của tiến trình, chỉ mang tính tham khảo định hướng chứ không phải phép đo phần cứng độc lập từng app.
3. **Độ trễ nhẹ (~0,5–1s) khi chuyển nhanh theme/ngôn ngữ lúc dịch vụ nền đang bận:**
   - `AppStateStore.SaveAndReloadSettingsAsync` gửi lệnh `ReloadConfigAsync` qua Named Pipe cho `BackgroundService` trước khi cập nhật `ThemeService`/`LocalizationService` trên UI thread, nên khi dịch vụ đang xử lý mẫu có thể trễ ~`0,5–1s` rồi giao diện mới đổi màu.
4. **Chiều cao tối thiểu cửa sổ (`MinHeight = 620`):**
   - Nếu bật Windows scaling `200%` trên màn hình `1920×1080` (diện tích logic `960×540`), chiều cao khả dụng nhỏ hơn `MinHeight = 620` nên cửa sổ sẽ tràn nhẹ cạnh dưới.
5. **Điều kiện dự báo cuối tháng:**
   - Để tránh dự báo sai lệch như V1 (`19/31` ngày đầu tiên), V2 yêu cầu tối thiểu **`24 giờ` dữ liệu hợp lệ hoặc `2 ngày` có dữ liệu thực tế** mới tính con số ước tính cuối tháng; trước mốc này sẽ hiện thông báo `"Đang thu thập dữ liệu."`.
