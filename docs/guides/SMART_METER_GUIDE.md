# Hướng Dẫn Kết Nối Ổ Cắm Thông Minh & Thiết Bị Đo Ngoài (`SMART_METER_GUIDE.md`)

Tài liệu này hướng dẫn cấu hình các thiết bị đo công suất ngoài cho **WattScope – PC Energy Monitor** nhằm đạt phép đo AC thực tế (`ExternalMeasured`), hiệu chỉnh đường cong PSU (`HybridCalibration`), và đồng bộ bộ đếm kWh ngoại tuyến.

---

## 1. Các Giao Thức & Thiết Bị Được Hỗ Trợ (`WattScope.SmartMeter`)

| Loại thiết bị (`SmartMeterProviderType`) | Giao thức / API | Thông số cấu hình chính | Ghi chú kỹ thuật |
|---|---|---|---|
| **MQTT Generic (`MqttGeneric`)** | MQTT v3.1.1 / v5 (`MQTTnet` 4.3.7, hỗ trợ TLS) | `Endpoint` (host:port), `TopicOrEntityId` (ví dụ `tele/pc_plug/SENSOR`), `Username`, `UseTls` | Hỗ trợ payload JSON Tasmota (`ENERGY.Power`, `ApparentPower`, `Factor`, `Total`), Zigbee2MQTT (`power`, `energy`), ESPHome/JSON hoặc số thực thuần (`W`). |
| **Home Assistant (`HomeAssistant`)** | HTTP/HTTPS REST `/api/states/{entity_id}` | `Endpoint` (`http://homeassistant.local:8123`), `TopicOrEntityId` (`sensor.pc_plug_power`), Long-Lived Access Token | Tự động đọc `unit_of_measurement` (`W`, `kW`, `VA`) và các thuộc tính `power_factor`, `voltage`, `current`. |
| **Shelly (`ShellyGen2`)** | Gen2/Gen3 RPC (`/rpc/Switch.GetStatus`, `PM1.GetStatus`, `EM1.GetStatus`, `EM.GetStatus`) + Gen1 fallback (`/status`) | `Endpoint` (`http://192.168.1.xxx`), `TopicOrEntityId` (kênh `0`, `1`...), `Username` + mật khẩu (Basic Auth nếu bật) | Tự động nhận diện đơn vị Wh (`aenergy.total`) hoặc Watt-phút trên Gen1 (`/ 60.0`). |
| **ESPHome (`EspHome`)** | HTTP Web Server REST `/sensor/{slug}` | `Endpoint` (`http://192.168.1.xxx`), `TopicOrEntityId` (tên slug sensor công suất), Basic Auth tùy chọn | Yêu cầu bật `web_server:` trong YAML ESPHome. |
| **TP-Link Tapo (`Tapo`)** | KLAP v2 cục bộ (`/app/handshake1`, `/app/handshake2`, `/app/request`) | `Endpoint` (IP cục bộ), `Username` (email TP-Link), mật khẩu tài khoản TP-Link | Đọc `current_power` (mW → W) và `today_energy` / `month_energy` (Wh). Nếu sai thông tin đăng nhập hoặc firmware không hỗ trợ KLAP v2, WattScope báo trạng thái `Disconnected` / `Faulted` rõ ràng và **không bao giờ tạo số đo giả**. |
| **USB HID UPS / Digital PSU (`UsbHidUps`, `DigitalPsu`)** | Win32 HID Power Device Class (Usage Page `0x84` / `0x85`) qua `hid.dll` & `setupapi.dll` | Cắm cáp USB dữ liệu của UPS/PSU; `TopicOrEntityId` (tùy chọn lọc chuỗi đường dẫn thiết bị) | Đọc thụ động Feature/Input Report (`0x34` ActivePower, `0x33` ApparentPower, `0x30` Voltage, `0x31` Current); không gửi lệnh điều khiển hay làm gián đoạn UPS. |

---

## 2. Phân Biệt `W` (Công Suất Thực) vs `VA` (Công Suất Biểu Kiến) & Hệ Số `PF`

WattScope tuân thủ nghiêm ngặt quy tắc không bao giờ đánh đồng `VA` với `W`:

1. **Thiết bị trả về `W` trực tiếp:** Dùng trực tiếp giá trị `W` và gắn nhãn `MeasurementType.ExternalMeasured` (`Confidence = High`).
2. **Thiết bị chỉ trả về `VA` và `PF` (Power Factor):** Tính `W = VA × PF`, gắn nhãn `MeasurementType.ExternalMeasured` (`Confidence = High`).
3. **Thiết bị chỉ trả về `VA` (không có `W` và không có `PF`):**
   - Nếu bật `AllowAssumedPowerFactor` (mặc định `0.90` cho PSU có Active PFC): tính `W = VA × AssumedPowerFactor` và gắn nhãn **`MeasurementType.Estimated`** (`Confidence = Medium`, ghi rõ giả định `PF`).
   - Nếu tắt `AllowAssumedPowerFactor`: giữ `PowerWatts = null` và đánh dấu **`MeasurementType.Unavailable` (`SensorStatus.Unsupported`)**.

---

## 3. Phạm Vi Đo (`SmartMeterPlugScope`) & Tránh Cộng Trùng

- **`WholeSetupAc` (Toàn bộ dàn máy):** Ổ cắm đo tổng điện năng gồm thùng máy PC + màn hình + thiết bị gắn cùng ổ cắm. Khi chọn chế độ `HardwareMeasurement`, WattScope dùng số đo ổ cắm làm `P_Total`; các cảm biến nội bộ (CPU/GPU/RAM/Monitor) chỉ hiển thị để phân tách chi tiết, **tuyệt đối không cộng chồng** lên `P_Total`.
- **`PcAcOnly` (Chỉ thùng máy PC):** Ổ cắm chỉ cắm dây nguồn PSU. WattScope dùng số đo ổ cắm làm `P_PC_AC`, sau đó cộng thêm `P_Monitors` và `P_ExternalDevices` để ra `P_Total`.

---

## 4. Đồng Bộ Điện Năng Ngoại Tuyến (`SyncOfflineEnergy`) & Xử Lý Reset Bộ Đếm

Khi máy tính tắt/ngủ hoặc kết nối tạm gián đoạn, nếu ổ cắm thông minh lưu bộ đếm kWh tích lũy (`CumulativeEnergyWh`):

- **`curr >= prev`:** Tính chính xác phần điện năng chênh lệch `(curr - prev) / 1000.0` kWh (`IntegrationMethod.HardwareCounter`).
- **`curr < prev` (Quay vòng 32-bit vs Reset bộ đếm):**
  - Chỉ nhận diện quay vòng 32-bit (`IntegrationMethod.CounterWrapped`) khi `prev > 0.9 × 2³²` và `curr < 0.1 × 2³²`.
  - Các trường hợp `curr < prev` khác (ví dụ người dùng reset thống kê trên app ổ cắm hoặc thay ổ cắm) được xử lý như **Counter Reset**: bỏ qua giá trị âm, ghi nhận `EnergyGapRecord` (`CounterResetDetected = true`), cập nhật mốc nền mới `prev = curr` và quay lại tích phân hình thang cho chu kỳ sống tiếp theo.

---

## 5. Bảo Mật Thông Tin Xác Thực Đa Phiên (`CrossSessionSecretStore`)

Mật khẩu MQTT, token Home Assistant, và thông tin đăng nhập Tapo **không bao giờ** lưu dạng văn bản thuần trong cơ sở dữ liệu SQLite hoặc tệp JSON cấu hình:

- **Chế độ User-Mode (`--user-mode`):** Lưu trong **Windows Credential Manager** (`advapi32.dll` `CredWriteW` / `CredReadW`, `CRED_TYPE_GENERIC`), kèm fallback DPAPI `DataProtectionScope.CurrentUser`.
- **Chế độ Windows Service (`LocalSystem` Session 0):** UI gửi bí mật qua Named Pipe cục bộ (`SaveSmartMeterSecret`, chặn `NetworkSid S-1-5-2`). Service mã hóa bằng **DPAPI `DataProtectionScope.LocalMachine`** tại `%ProgramData%\WattScope\secrets.dat` với NTFS ACL khóa chặt chỉ cho phép `SYSTEM` (`S-1-5-18`) và `Administrators` (`S-1-5-32-544`).
