# Kiểm toán UI/UX WattScope V1 → V2 (`UI_UX_AUDIT_V2.md`)

Tài liệu đối chiếu các lỗi UI/UX phát hiện trên WattScope V1 (tham chiếu ảnh V1 tại `docs/screenshots/v1/` và phân tích mã nguồn V1) với trạng thái khắc phục thực tế trên WattScope V2 (`docs/screenshots/v2/`).

---

## Tổng quan phân loại mức độ (P0 – P3)

| ID | Mức độ | Vấn đề trên V1 | Trạng thái trên V2 | Bằng chứng xác minh |
|---|---|---|---|---|
| **A01** | **P0** | **Dropdown `ComboBox` chữ trắng nền trắng (unreadable):** `ComboBox` không ghi đè control template + `Popup` dùng nền Aero2 sáng trong khi chữ kế thừa màu sáng (`#F3F6FA`). | **Đã sửa** | `dropdown_history_preset_dark.png`, `dropdown_billing_mode_dark.png`, `dropdown_settings_psu_dark.png`, `dropdown_settings_smartmeter_dark.png`, `settings_light_dropdown.png` (kiểm tra cả Dark & Light). |
| **A02** | **P0** | **14 tab điều hướng quá tải & phân mảnh:** Sidebar 14 mục (Overview, Components, App Attribution, Timeline, Gaps, Bill, Forecast, Simulator, Insights, Hardware & Calibration, Reports, Settings, Diagnostics, About) lặp dữ liệu và khó dùng. | **Đã sửa** | Hợp nhất còn 5 trang (`Tổng quan`, `Thiết bị`, `Lịch sử`, `Tiền điện`, `Cài đặt`) + toggle `Cơ bản / Nâng cao` (`overview_dark.png`). |
| **A03** | **P0** | **Thiếu cách thoát hẳn UI nhưng vẫn đo nền:** V1 ẩn cửa sổ giữ nguyên ~`203 MB` Working Set và vẫn polling nền; không có lựa chọn giải phóng visual tree hoặc thoát UI độc lập. | **Đã sửa** | `AppStateStore` dừng polling khi đóng cửa sổ (`0% CPU`, `0 KB/s disk I/O`); nút `"Thoát hoàn toàn UI (giữ dịch vụ nền)"` trong `Cài đặt` & Tray giải phóng 100% RAM UI trong khi `BackgroundService` vẫn tăng `samples_raw` (`11.899 → 11.904`). |
| **A04** | **P1** | **Biểu thức giao diện Light Mode & đổi theme trực tiếp:** `MergedDictionaries` trong `ThemeService` chèn sai thứ tự (`Insert` vs `Add`) khiến màu Dark ghi đè Light hoặc control đọc nhầm `StaticResource`. | **Đã sửa** | Đã sửa precedence trong `ThemeService.cs` & `LocalizationService.cs`, thêm `AccentTextBrush`/`WarningTextBrush`; `overview_light.png`, `devices_light.png`, `history_light.png`, `billing_light.png`, `settings_light_dropdown.png` + test live toggle `Light -> Dark` đổi màu trong `<1s` (`overview_after_live_toggle.png`). |
| **A05** | **P1** | **Dự báo tháng chia nhầm theo ngày dương lịch (`19/31`) & nhảy giá bất thường:** Mới chạy vài giờ đầu ngày 19 mà dự báo chia trung bình tuyến tính cho 19 ngày. | **Đã sửa** | `EnergyForecasterAndSimulator` dùng `ActiveDaysObserved`; khi `< 24h` và `< 2 ngày` hiển thị trạng thái `"Đang thu thập dữ liệu."` minh bạch (`overview_dark.png`). |
| **A06** | **P1** | **Đơn vị & ngôn ngữ pha trộn Việt – Anh (`VNĐ`, `IPC RTT`, dấu `.` thập phân):** V1 lẫn `VNĐ`, `Burn Rate`, chuỗi tiếng Anh trong giao diện tiếng Việt. | **Đã sửa** | Chuẩn hóa `238` khóa `vi-VN`/`en-US`, hiển thị `đ`, `đ/giờ`, `,` thập phân, `dd/MM/yyyy` (`overview_dark.png`, `overview_en_light.png`, `settings_en_light.png`). |
| **A07** | **P1** | **Mặc định PSU 550W Bronze & màn hình 38W sai lệch:** Tự giả định `550W 80 PLUS Bronze` khi người dùng chưa cấu hình, và màn hình 21,5" bị tính tối đa 38W. | **Đã sửa** | Đổi mặc định chưa hiệu chỉnh sang `Generic 450W` (~72%) kèm nhãn `"Chưa hiệu chỉnh"`; cập nhật profile `MSI MP223` xuống `8,5–22 W` (`devices_dark.png`, `settings_dark.png`). |
| **A08** | **P1** | **Single-instance bật lỗi `MessageBox` & mất Tray icon:** Mở `WattScope.exe` lần 2 hiện popup lỗi thay vì khôi phục cửa sổ; V1 `NotifyIcon` biến mất không mở lại được UI. | **Đã sửa** | `App.xaml.cs` dùng `EventWaitHandle` kích hoạt lại cửa sổ chính khi mở lần 2; khôi phục giao diện qua Tray hoặc chạy lại `WattScope.exe`. |
| **A09** | **P2** | **Đồ họa biểu đồ & tương tác thiết bị tĩnh:** V1 không có chart tương tác hover trên Overview/History; thẻ linh kiện thiếu expand chi tiết & tooltip giải thích thuật ngữ. | **Đã sửa** | Thêm `InteractivePowerChart` (hover tooltip + vạch khoảng nghỉ không nội suy), `devices_expanded_dark.png` (click thẻ GPU mở `34 °C · 1759 MHz · Độ tin cậy 95%`), các nút `(?)` giải thích `Ước tính`, `Dự kiến cuối tháng`, `Sơ đồ luồng công suất`. |
| **A10** | **P2** | **Thiếu First-Run Wizard & Mini Monitor:** Người dùng mới vào thẳng giao diện phức tạp không có bước chọn ngôn ngữ / PSU / chế độ chạy. | **Đã sửa** | Bổ sung `FirstRunWindow` 3 bước (`firstrun_step1..3.png`) và `MiniMonitorWindow` nổi (`minimonitor_dark.png`). |
| **A11** | **P3** | **Khung lịch `DatePicker` popup & bố cục `Tùy chỉnh` trong Dark Mode:** Popup `Calendar` mặc định dùng nền trắng Aero2 và ô preset bị ép hẹp cạnh `DatePicker`. | **Đã sửa** | Bổ sung `WattScopeCalendarItemStyle` / `CalendarDayButton` / `CalendarButton` Dark & Light Liquid Glass cùng `WrapPanel` giữ nguyên độ rộng preset (`datepicker_calendar_dark.png`). |
| **A12** | **P3** | **Cắt viền ký tự `☾` & độ trễ toggle ~0,5–1s:** Nút `"☀ / ☾"` trước đây dùng glyph Unicode dễ chạm mép; `SaveAndReloadSettingsAsync` chờ `ReloadConfigAsync` qua IPC trước khi cập nhật UI. | **Đã sửa phần lớn (còn trễ IPC nhẹ)** | Đã thay bằng **vector Sun/Moon icon** sắc nét không cắt viền (`overview_dark.png`, `overview_light.png`); nút chuyển đổi hoạt động `< 1s` (`overview_after_live_toggle.png`), chỉ còn độ trễ nhẹ ~`0,5–1s` chờ IPC reload cấu hình nền. |

---

## Kiểm tra điều hướng bàn phím & khả năng tiếp cận (Accessibility)

- `FocusVisualStyle`: đã áp dụng khung viền nhấn mạnh khi điều hướng bằng `Tab` trên thanh điều hướng, nút chuyển `Cơ bản / Nâng cao`, `ComboBox`, và nút hành động chính.
- Kiểm thử thực tế bằng bàn phím (`Tab`, `Alt+Down`, `Up/Down`, `Enter`, `Escape`) trên các `ComboBox` ở `Lịch sử`, `Tiền điện`, `Cài đặt` hoạt động ổn định, không bị kẹt focus trong popup.
- Độ tương phản Light Mode đạt WCAG AA (`#059669` / `#047857` cho text xanh nhấn, `#B45309` cho cảnh báo cam/hổ phách trên nền `#FFFFFF` / `#F3F6FA`).
