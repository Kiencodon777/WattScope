# Báo cáo bản địa hóa & định dạng vùng (`LOCALIZATION_REPORT.md`)

**Phạm vi:** Giao diện `WattScope.UI`, `WattScope.Installer`, chuỗi định dạng trong `WattScope.Core`, bộ tài nguyên XAML `Strings.vi-VN.xaml` và `Strings.en-US.xaml`.

---

## 1. Kiểm toán bộ từ điển XAML

Kết quả phân tích trực tiếp 2 tệp tài nguyên (`src/WattScope.UI/Resources/Strings.vi-VN.xaml` và `Strings.en-US.xaml`):

| Chỉ số | Kết quả |
|---|---|
| Tổng số khóa trong `Strings.vi-VN.xaml` | **238 khóa** |
| Tổng số khóa trong `Strings.en-US.xaml` | **238 khóa** |
| Khóa thiếu bên `en-US` | **0** (`[]`) |
| Khóa thiếu bên `vi-VN` | **0** (`[]`) |
| Ngôn ngữ mặc định khi khởi tạo | **`vi-VN` (Tiếng Việt)** |
| Chuyển đổi ngôn ngữ nóng (Runtime toggle `VI / EN` & ComboBox Settings) | **Hoạt động trực tiếp** (`overview_dark.png` ↔ `overview_en_dark.png` / `overview_en_light.png`) |

> Ghi chú kỹ thuật: Đã xử lý lỗi `MergedDictionaries` trong `LocalizationService.cs` (xóa sạch cả `Strings.*.xaml` preload lẫn bộ từ điển động trước đó trước khi chèn bộ mới), đảm bảo không còn hiện tượng tiếng Việt bị bộ preload giữ lại khi chuyển sang `en-US`.

---

## 2. Chuẩn hóa thuật ngữ & định dạng Việt Nam (`vi-VN`)

Các lỗi pha trộn ngôn ngữ/đơn vị trên V1 đã được xử lý:

| Thành phần | V1 (Cũ) | V2 (Chuẩn hóa) |
|---|---|---|
| **Đơn vị tiền tệ** | Lẫn lộn `VNĐ`, `VND`, `đ` | Thống nhất **`đ`** và **`đ/giờ`** ở toàn bộ KPI, biểu đồ, bảng EVN (`1.297 đ`, `298 đ/giờ`) |
| **Dấu phân cách số** | Lẫn lộn `.` và `,` kiểu Anh | `CultureInfo("vi-VN")` trong `WattScopeFormat`: dấu **`,`** thập phân (`174,1 W`, `0,759 kWh`), dấu **`.`** hàng nghìn (`1.901 đ/kWh`) |
| **Định dạng ngày tháng** | Lẫn lộn `yyyy-MM-dd` / `MM/dd/yyyy` | Thống nhất **`dd/MM/yyyy`** (`01/12/2026 → 31/12/2026`, `19/12/2026`) |
| **Nhãn điều hướng & chế độ** | 14 nhãn tiếng Anh hoặc dịch máy (`Timeline`, `Burn Rate`, `Gaps`) | 5 mục ngắn gọn: `Tổng quan`, `Thiết bị`, `Lịch sử`, `Tiền điện`, `Cài đặt`; `Cơ bản / Nâng cao` (`Simple / Advanced`), `Ghim / Khóa` trên `Mini Monitor`. |
| **Thuật ngữ chuyên ngành có chú giải `(?)`** | Không có giải thích | Thêm nút `(?)` giải thích `Ước tính`, `Dự kiến cuối tháng`, `Sơ đồ luồng công suất`, `Ngân sách PC tối đa`, `Khoảng nghỉ / thiếu dữ liệu` |
| **Installer V2 (`WattScope.Installer`)** | Giao diện cũ pha tiếng Anh | Giao diện Dark Glass tiếng Việt nhất quán, hiển thị phiên bản `2.0.0`, hỗ trợ tham số `--minimized` cho auto-start |

---

## 3. Kiểm chứng chuyển đổi `vi-VN` ↔ `en-US` trên ảnh thực tế & không còn chuỗi hardcode

- **Độ phủ 1:1 (`238 / 238` khóa):** Toàn bộ 5 Views (`OverviewView`, `DevicesView`, `HistoryView`, `BillingPageView`, `SettingsView`), `MiniMonitorWindow` (`Ghim / Pin`, `Khóa / Lock`, `Độ mờ / Opacity`) và `FirstRunWindow` đều bind `{DynamicResource ...}` — **không còn chuỗi tiếng Việt hardcode** trong Views/MiniMonitor/FirstRun. Ngoài ra, các khóa tiền tố trên trang Tiền điện (`Billing.*`) đã được gắn `xml:space="preserve"` kết hợp `TariffMetadataText` trong `BillingPageViewModel` để hiển thị chuẩn khoảng trắng (`Hiệu lực: 01/11/2026 · VAT: 8% · Nguồn: cskh.evnspc.vn`), và `DevicesViewModel.CleanSensorDisplayName` bản địa hóa `"PSU-Powered USB/HID Peripherals"` thành `"Thiết bị USB/HID dùng nguồn PC"` ở chế độ `Cơ bản` (`vi-VN`).
- `overview_dark.png` / `overview_light.png`: giao diện `vi-VN` (`Tổng quan tiêu thụ điện`, `Tổng công suất`, `Ước tính`, `Hôm nay`, `Tháng này`, `Dự kiến cuối tháng`, `Đang thu thập dữ liệu.`).
- Bộ ảnh `en-US` trên Light Mode (`overview_en_light.png`, `devices_en_light.png`, `history_en_light.png`, `billing_en_light.png`, `settings_en_light.png`) và Dark Mode (`overview_en_dark.png`) xác nhận toàn bộ sidebar (`Overview`, `Devices`, `History`, `Billing`, `Settings`), nút vòng đời (`Close Window`, `Exit UI Completely`, `Stop Monitoring`), trạng thái (`Collecting data.`, `Hardware Reported`, `Estimated`, `Selected Day Summary`, `Uncalibrated`) chuyển sang tiếng Anh đồng bộ.

---

## 4. Điểm lưu ý còn lại

- Trong mã nguồn backend/chẩn đoán (`Capabilities` / `DiagnosticDetail` khi bật `Chế độ Nâng cao`), một số chuỗi log kỹ thuật từ driver/Windows (`Windows Energy Meter RAPL hardware counter`, `DDC/CI brightness=100%`) giữ tiếng Anh kỹ thuật gốc; đồng thời trường `DecisionTitle` lưu từ bản cache EVNSPC (`Quyết định 2892/QĐ-BCT (Đã xác minh EVNSPC)`) hiển thị nguyên văn tên văn bản chính thức từ `TariffSchedule`. Giao diện người dùng phổ thông (`Chế độ Cơ bản`) sạch sẽ 100% theo ngôn ngữ đang chọn.
