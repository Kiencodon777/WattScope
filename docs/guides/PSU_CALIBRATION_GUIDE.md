# PSU_CALIBRATION_GUIDE.md — Hướng dẫn Hiệu chỉnh Nguồn (PSU) & Đường cong Màn hình

Hướng dẫn này giúp giảm sai số ước tính AC trong **WattScope** từ mô hình mặc định (`550 W 80 PLUS Bronze`, sai số thường ±12–20%) xuống mức sát thực tế đo tại ổ cắm.

---

## 1. Khi nào cần hiệu chỉnh PSU?

- Mặc định ban đầu, WattScope đặt cấu hình giả định `Generic 550W 80 PLUS Bronze` (`IsUserConfigured = false`) và luôn hiển thị thông báo nhắc chưa hiệu chỉnh.
- Bạn nên thực hiện ít nhất một trong hai bước sau:
  1. **Khai báo đúng thông số PSU vật lý:** Nhập công suất danh định (`RatedWatts`, ví dụ `650 W`, `750 W`) và chuẩn hiệu suất (`80 PLUS Standard / Bronze / Gold / Platinum / Titanium`) trong trang **Hiệu chỉnh (Calibration)** hoặc **Cài đặt (Settings)**.
  2. **Hiệu chỉnh Hybrid bằng ổ cắm đo điện ngoài:** Dùng ổ cắm thông minh (Shelly, Tapo, Home Assistant, ESPHome) hoặc đồng hồ đo công suất ngoài để ghi cặp mẫu `(P_DC nội bộ, P_PC_AC đo ngoài)`.

---

## 2. Quy trình Hiệu chỉnh Hybrid theo Hồ sơ Tác vụ (`CalibrationService`)

Để đường cong hiệu suất $\eta(L)$ và hệ số tác vụ chính xác, nên thu mẫu ở 4–5 mức tải khác nhau (tối thiểu 30–60 giây mỗi mức sau khi ổn định nhiệt):

| Hồ sơ tác vụ (`WorkloadTag`) | Tình huống thu mẫu gợi ý | Mức tải PSU điển hình |
|---|---|---|
| `Idle` | Màn hình desktop nhàn rỗi, đóng ứng dụng nặng | `5% – 12%` |
| `Light` | Duyệt web, xem video, tác vụ văn phòng nhẹ | `12% – 25%` |
| `Work` | Biên dịch code, xử lý ảnh, đa nhiệm | `25% – 45%` |
| `Gaming` | Chơi game 3D tải cả CPU và GPU | `45% – 75%` |
| `Render` | Stress test / render CPU + GPU kéo dài | `75% – 100%` |

Mỗi cặp đo tạo một `CalibrationSample` gồm:
- `EffectivePsuEfficiency = clamp(PDcWatts / ExternalPPcAcWatts, 0.30, 0.99)`
- `ResidualWatts = ExternalPPcAcWatts - EstimatedPPcAcWatts`

`CalibrationService.UpdateProfile()` tính giá trị trung vị (`median`) theo từng dải tải và từng hồ sơ tác vụ để chống nhiễu từ các đỉnh gai đơn lẻ, sau đó lưu `CalibratedPsuCurve` và `WorkloadScaleFactors` để chế độ `HybridCalibration` sử dụng ngay cả khi tháo ổ cắm đo rời ra.

---

## 3. Hiệu chỉnh Đường cong Công suất Màn hình (`MonitorBrightnessCalibrationProfile`)

1. Tắt/ngắt tạm PC hoặc đo riêng ổ cắm màn hình để loại trừ công suất thùng máy.
2. Ghi lại công suất thực tế tại ít nhất 2 mốc độ sáng (ví dụ `0%` hoặc `20%` và `100%`), cùng công suất chờ (`StandbyWatts`, thường `0.3 – 0.8 W`).
3. `CalibrateMonitorBrightness()` khớp tự động `MinWatts` và `MaxWatts` theo hàm mũ $\gamma = 1.2$:
   $$P_{\text{mon}}(b) = P_{\text{min}} + \left(\frac{b}{100}\right)^{1.2}\cdot(P_{\text{max}} - P_{\text{min}})$$
4. Khi bật DDC/CI, WattScope tự đọc độ sáng hiện tại của màn hình và suy ra công suất AC với độ chính xác cao hơn nhiều so với giá trị mặc định `12–38 W`.
