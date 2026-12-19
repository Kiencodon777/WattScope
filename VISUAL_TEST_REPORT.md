# Báo cáo kiểm thử giao diện & trực quan (`VISUAL_TEST_REPORT.md`)

**Thư mục ảnh đối chiếu:**
- V1 gốc: `docs/screenshots/v1/` (`2` ảnh `.jpg` tham chiếu dashboard V1)
- V2 thực tế: `docs/screenshots/v2/` (`33` ảnh `.png` chụp từ `dist\WattScope.exe`, `dist\WattScopeSetup.exe`, và bản portable cô lập cho `FirstRunWindow`)

---

## 1. Danh mục ảnh V2 đã chụp & kiểm tra trực quan (`read_file`)

### A. 5 Trang chính — Dark Mode (`vi-VN` & `en-US`)
| Tệp ảnh | Nội dung kiểm tra | Kết quả trực quan |
|---|---|---|
| `overview_dark.png` | Trang `Tổng quan`: pill `"Cơ bản"` sáng nổi, icon vector Sun/Moon không cắt viền, `Bậc 1 · 1.901 đ/kWh`, KPI + dự báo cuối tháng (`10.321 đ · ~5,027 kWh (2 ngày có dữ liệu)`), `InteractivePowerChart` trực tiếp | Đạt — phân cấp chữ/số rõ ràng, màu nhấn xanh ngọc hài hòa, zero cắt chữ. |
| `overview_en_dark.png` & `*_en_light.png` | Chuyển `en-US` trên cả Dark và Light Mode (`overview_en_light.png`, `devices_en_light.png`, `history_en_light.png`, `billing_en_light.png`, `settings_en_light.png`) | Đạt — toàn bộ sidebar (`Overview/Devices/History/Billing/Settings`), đơn giá `1,901 đ/kWh`, `PSU-Powered USB/HID Peripherals`, chế độ (`Simple/Advanced`), nút vòng đời (`Close Window / Exit UI Completely / Stop Monitoring`) chuyển tiếng Anh 1:1. |
| `devices_dark.png` | Trang `Thiết bị & Ứng dụng` (`Simple Mode`): Sơ đồ luồng công suất + tên linh kiện gọn (`CPU`, `NVIDIA GeForce GTX 1050 Ti`, `Thiết bị USB/HID dùng nguồn PC`) không lộ hậu tố `(RAPL_0_PKG)` / `(GPU Board)` | Đạt — nhãn `Cảm biến phần cứng` / `Ước tính` tách biệt rõ, bản địa hóa USB/HID sạch 100%. |
| `devices_expanded_dark.png` | Click thẻ `NVIDIA GeForce GTX 1050 Ti` để mở chi tiết | Đạt — hiện `34 °C · 1759 MHz · Độ tin cậy 95%`, không giật layout. |
| `history_dark.png` | Trang `Lịch sử tiêu thụ`: biểu đồ vùng xám `Nghỉ / Tắt máy / Thiếu dữ liệu`, `Chi tiết ngày đã chọn` khớp tổng cả ngày (`1.568 đ / 0,766 kWh / TB 178,1 W · Đỉnh 303,0 W`), switch `W / kWh / đ` | Đạt — không nội suy đường qua vùng tắt máy, số liệu nhất quán giữa KPI trên và thẻ tổng kết dưới. |
| `billing_dark.png` | Trang `Tiền điện & Dự báo`: đơn giá EVN 5 bậc bán lẻ (`Bậc 1: 1.901 đ/kWh`), VAT 8%, trạng thái `Đã xác minh từ nguồn chính thức`, dòng `Hiệu lực: 01/11/2026 · VAT: 8% · Nguồn: cskh.evnspc.vn` giãn cách chuẩn, thanh tiến trình ngân sách `ProgressBar` gắn màu ngữ nghĩa, mô phỏng What-If | Đạt — badge xanh EVNSPC dễ nhìn, bố cục cân đối, không dính dấu hai chấm/dấu chấm giữa. |
| `settings_dark.png` & `settings_advanced_dark.png` | Trang `Cài đặt`: cụm nút điều khiển vòng đời (`Đóng giao diện (tiếp tục đo nền)`, `Thoát hoàn toàn UI (giữ dịch vụ nền)`, `Dừng giám sát`) ngay trong `Cài đặt → Chung`, `Bộ nguồn (PSU)` badge `Chưa hiệu chỉnh`, mục `Nâng cao` mở rộng | Đạt — thao tác điều khiển dịch vụ nền/UI nằm ngay mục Chung dễ tiếp cận. |

### B. 5 Trang chính — Light Mode (WCAG AA) & Live Toggle
| Tệp ảnh | Nội dung kiểm tra | Kết quả trực quan |
|---|---|---|
| `overview_light.png` | Trang `Tổng quan` Light Mode (`#F3F6FA` / `#FFFFFF` / `#059669`), pill `"Cơ bản"` & icon vector Sun/Moon crisp | Đạt — chữ số xanh đậm/xanh dương/tím tương phản cao trên nền sáng. |
| `devices_light.png` | Trang `Thiết bị` Light Mode (`Simple Mode`: `CPU` & `NVIDIA GeForce GTX 1050 Ti` gọn) | Đạt — viền thẻ `#E2E8F0` mảnh rõ, badge phần cứng/ước tính đọc dễ. |
| `history_light.png` | Trang `Lịch sử` Light Mode (`Chi tiết ngày đã chọn` khớp tổng `1.568 đ / 0,767 kWh`) | Đạt — vùng nghỉ xám nhạt dịu mắt, đường công suất xanh sắc nét. |
| `billing_light.png` | Trang `Tiền điện` Light Mode + thanh tiến trình `ProgressBar` ngân sách tháng | Đạt — ô nhập số, badge EVNSPC và nút lưu `Lưu cấu hình` rõ nét. |
| `settings_light_dropdown.png` | Trang `Cài đặt` Light Mode + mở dropdown `Bộ nguồn (PSU)` | Đạt — popup sáng viền rõ, mục hover nổi xanh nhạt, chữ `#0F172A` đọc rõ 100%. |
| `overview_after_live_toggle.png` | Bấm trực tiếp nút `☀ / ☾` từ Light → Dark trên bản chạy thật | Đạt — chuyển đổi Dark Mode hoàn chỉnh trong `< 1s` (`rgb(237,243,249)` → `rgb(14,21,31)`). |

### C. Dropdown, DatePicker, Mini Monitor, First-Run & Installer
| Tệp ảnh | Nội dung kiểm tra | Kết quả |
|---|---|---|
| `dropdown_history_preset_dark.png` | Mở `ComboBox` preset trên trang `Lịch sử` (Dark Mode) | Đạt — không còn lỗi nền trắng chữ trắng của V1; item hover viền xanh rõ ràng. |
| `dropdown_billing_mode_dark.png` | Mở `ComboBox` cách tính tiền điện trên trang `Tiền điện` (Dark Mode) | Đạt — 3 tùy chọn hiển thị đầy đủ, đọc tốt. |
| `dropdown_settings_psu_dark.png` & `dropdown_settings_smartmeter_dark.png` | Mở `ComboBox` PSU & loại Smart Meter trên `Cài đặt` (Dark Mode) | Đạt — danh sách MQTT / HTTP / Shelly / Tapo / ESPHome / Modbus / UPS đọc tốt. |
| `datepicker_calendar_dark.png` | Chọn `Tùy chỉnh` và mở `DatePicker` popup `Calendar` trên `Lịch sử` (Dark Mode) | Đạt — preset `"Tùy chỉnh"` giữ nguyên độ rộng `MinWidth=180` không bị ép, popup `Calendar` đồng bộ **Dark Liquid Glass** (`#151D28`, ngày chọn xanh ngọc, ngày hôm nay viền xanh dương). |
| `minimonitor_dark.png` & `minimonitor_light.png` | Cửa sổ nổi `Mini Monitor` (`320×175`) chụp độc lập không bị che ở cả Dark & Light Mode | Đạt — hiển thị gọn `163,0 W` / `160,4 W`, `EVN Bậc 1`, các nút `Ghim` / `Khóa` / `Độ mờ` bản địa hóa rõ ràng, zero cắt chữ. |
| `firstrun_step1.png`, `firstrun_step2.png`, `firstrun_step3.png` | Wizard lần đầu chạy trên bản portable cô lập trong `%TEMP%` | Đạt — 3 bước mượt mà, không vỡ chữ, không cắt nút `Tiếp theo / Hoàn tất`. |
| `installer_v2.png` | Cửa sổ cài đặt `WattScopeSetup.exe` v2.0.0 | Đạt — đồng bộ Minimal Liquid Glass Dark, nút rõ ràng. |

---

## 2. Kiểm thử đa độ phân giải & DPI Scaling

- **Môi trường màn hình vật lý:** `1920 × 1080`, DPI hệ thống `96 DPI (100%)`, WorkingArea `1920 × 1032`.
- **Ảnh chụp đa kích thước cửa sổ thực tế:**
  - `overview_1280x720.png` (`1280 × 720` — tương đương viewport `1920 × 1080 @ 150% DPI`): thanh trên không tràn, các thẻ KPI giữ đúng 3 cột, biểu đồ hiển thị trọn vẹn (người dùng cuộn nhẹ xuống phần phân bổ linh kiện).
  - `overview_1366x768.png` (`1366 × 768`): toàn bộ thẻ + trục thời gian biểu đồ hiển thị cân đối.
  - `overview_1920x1032.png` (`1920 × 1032` maximize trên WorkingArea): hiển thị trọn vẹn cả phần `Phân bổ công suất theo nhóm linh kiện` mà không cần cuộn.
  - `AllV2ViewsAndWindows_InitializeComponentAndMeasure_InDarkAndLightThemes` (trong `115/115` automated tests): kiểm chứng measure/arrange tất cả View & Window trên cả Dark và Light không văng exception hay layout collapse.
- **Giới hạn chưa kiểm tra vật lý (`NOT VERIFIED`):**
  - Màn hình vật lý `2560 × 1440` và thao tác đổi OS Windows DPI relogin ở `125% / 150% / 200%` chưa thử trực tiếp trên phần cứng màn hình thực. Lưu ý lý thuyết ở `1920 × 1080 @ 200% DPI`: kích thước logic chỉ còn `960 × 540`, nhỏ hơn `MinHeight = 620` của `MainWindow` nên viền dưới cửa sổ sẽ vượt nhẹ chiều cao màn hình nếu mở ở tỉ lệ 200% trên màn Full HD.

---

## 3. Ghi nhận giới hạn thu thập ảnh / P3 còn lại

1. **Tray `ContextMenu`:** Đã xác minh tồn tại `NotifyIcon` (`tray_search_found = true`) và đóng/mở cửa sổ + thoát hoàn toàn UI hoạt động ổn định, tuy nhiên Windows 11 đặt icon vào tray overflow flyout khiến automation không chụp trực tiếp popup context menu của taskbar overflow.
2. **Độ trễ IPC khi chuyển nhanh theme/ngôn ngữ (~`0,5–1s`):** Thao tác bấm trực tiếp icon Sun/Moon hoặc `VI / EN` gửi `ReloadConfigAsync` qua IPC trước khi cập nhật UI nên có khoảng trễ ngắn dưới 1 giây trước khi giao diện đổi sắc thái.
3. *(Các điểm từng ghi nhận trước đó như `Calendar` nền trắng Aero2 và cắt nhẹ viền ký tự `☾` đều đã được M3 khắc phục hoàn chỉnh và xác nhận lại qua `datepicker_calendar_dark.png`, `overview_dark.png`, `overview_light.png`.)*
