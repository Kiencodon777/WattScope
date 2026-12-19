# Báo cáo độ chính xác đo lường & biểu giá điện (`MEASUREMENT_ACCURACY_REPORT.md`)

**Cấu hình phần cứng máy kiểm thử (Ground Truth):**
- **CPU:** Intel Core i5-11400F (12 luồng, không có iGPU)
- **GPU:** NVIDIA GeForce GTX 1050 Ti (Driver `582.66`, Board power limit `75 W`)
- **Bo mạch chủ:** ASUSTeK PRIME H510M-K R2.0
- **RAM:** 2× DDR4 (16 GB @ 3200 MT/s)
- **Ổ cứng:** `TEAM T253LE240G` (SATA SSD), `ST3500312CS` (HDD), `WDC WD800JD-75MSA3` (HDD)
- **Màn hình:** MSI MP223 (21,45" VA, DDC/CI hỗ trợ)
- **Hệ điều hành:** Windows 11 Pro (`10.0.26200`) — Chế độ chạy kiểm chứng: `UserMode` (không chạy dưới quyền Admin/LocalSystem)

---

## 1. Độ chính xác từng nguồn cảm biến & mô hình ước tính

| Linh kiện | Provider / Cơ chế V2 | Giá trị đo thực tế quan sát | Phân loại nguồn & sai số | Cải thiện V2 so với V1 |
|---|---|---|---|---|
| **CPU Package** (`i5-11400F`) | `WindowsEnergyMeterProvider` (`RAPL_Package0_PKG`) | `30,9 – 70,6 W` tùy tải | **Cảm biến phần cứng (`±4%`)**, không cần Admin | Chống tính trùng (`deduplicationNotes` loại trừ `PP0`/`PP1` khỏi tổng vì đã nằm trong `PKG`). |
| **GPU** (`GTX 1050 Ti`) | `NvmlGpuProvider` → `nvmlDeviceGetSamples(NVML_TOTAL_POWER_SAMPLES)` | `37,0 – 46,2 W` khi tải, `~6,5 W` idle | **Cảm biến phần cứng (`±5%`)** | **Sửa lỗi V1:** Pascal GTX 1050 Ti báo `NotSupported` ở `nvmlDeviceGetPowerUsage`, V2 chuyển sang `nvmlDeviceGetSamples` đọc được số phần cứng thật (và có fallback `u_eff` nếu driver không trả samples). |
| **Màn hình** (`MSI MP223`) | `DdcCiMonitorProvider` + `MonitorProfileCatalog` | `22,0 W` (tại độ sáng DDC/CI `100%`) | **Ước tính từ DDC/CI + Profile (`±20%`)** | **Sửa lỗi V1:** V1 gán trần `38 W`; V2 khớp đúng profile `MSI MP223` (`p_min = 8,5 W`, `p_max = 22 W`, `standby = 0,5 W`). |
| **Bộ nguồn (PSU)** | `PsuEfficiencyModel` (`Generic 450W`) | Tổn hao `41,6 – 54,8 W` (`η ≈ 72,8–73,4%` ở tải ~`28–34%`) | **Ước tính — `Chưa hiệu chỉnh`** | **Sửa lỗi V1:** Bỏ mặc định ảo `550W 80 PLUS Bronze` (~83%) khi chưa chọn PSU; chuyển sang `Generic 450W` (~72%) kèm badge `"Chưa hiệu chỉnh"` rõ ràng. |
| **Bo mạch chủ / VRM** (`PRIME H510M-K R2.0`) | `WmiInventoryProvider` (`Win32_BaseBoard`) | `22,3 – 24,1 W` (`12 W` idle + `8%×(CPU+RAM)` + `6 W` cho 3 thiết bị PCIe non-GPU) | **Ước tính (`±30%`)** | Minh bạch công thức & biên sai số trong JSON & UI chi tiết. |
| **RAM** (`2× DDR4-3200`) | `WmiInventoryProvider` (`Win32_PhysicalMemory`) | `5,1 – 5,2 W` | **Ước tính (`±25%`)** | Tính theo số DIMM, thế hệ DDR4, tốc độ `3200 MT/s` và % sử dụng bộ nhớ thực tế. |
| **Ổ cứng & USB/HID** | `WmiInventoryProvider` (`PhysicalDisk` + USB PnP) | HDD `4,5 W`/ổ, SSD `0,9–2,5 W`, 4 USB/HID `2,5 W` | **Ước tính (`±30–35%`)** | Đo trực tiếp `% Disk Time` thực tế (`21,6%–73,1%` trên SSD hệ thống). |
| **LHM CPU MSR / SuperIO** | `LibreHardwareMonitor` | Không khả dụng trong `UserMode` | `RequiresAdmin` | Báo rõ lý do cần Windows Service (`LocalSystem`) trong phần chẩn đoán; RAPL vẫn hoạt động bình thường qua EMI. |

---

## 2. Xác minh biểu giá điện EVN (`2892/QĐ-BCT`)

Kiểm tra trực tiếp bằng `EvnTariffUpdater` (bản sửa P0 phân biệt biểu giá **bán lẻ sinh hoạt** với **bán buôn nông thôn**) đối chiếu nguồn chính thức EVNSPC:
- **Trạng thái xác minh:** `verifiedFromOfficialWeb = true` (`SourceKind = OfficialWebVerified`)
- **URL chính thức:** `https://cskh.evnspc.vn/TraCuu/ThongTinGiaDien`
- **Mã phiên bản & Hiệu lực:** `EVN-2892-QĐ-BCT-2026-11-01` (hiệu lực từ `01/11/2026`, VAT `8%`)
- **SHA-256 nội dung xác minh:** `5b4ba2c8e8574e29f1d7cb8847d4b29a03c0f2d8283ae6689b8358cbcd4c4fcc`
- **5 bậc thang bán lẻ sinh hoạt (chưa VAT):**
  - Bậc 1 (`0 – 100 kWh`): `1.901 đ/kWh`
  - Bậc 2 (`100 – 200 kWh`): `2.289 đ/kWh`
  - Bậc 3 (`200 – 400 kWh`): `2.894 đ/kWh`
  - Bậc 4 (`400 – 700 kWh`): `3.456 đ/kWh`
  - Bậc 5 (`> 700 kWh`): `3.844 đ/kWh`
- **Ghi chú sửa lỗi P0 (`TariffHtmlParser`):** Trang `cskh.evnspc.vn/TraCuu/ThongTinGiaDien` chứa đồng thời bảng **Giá bán lẻ điện cho sinh hoạt** (`1.901 / 2.289 / 2.894 / 3.456 / 3.844 đ/kWh`) và bảng **Giá bán điện cho mục đích sinh hoạt** (bán buôn nông thôn `1.582 / 1.795 / 2.236 / 2.754 / 3.142 đ/kWh`). Đã sửa `ExtractEvnSpcResidentialText` để chỉ khớp khối `bán lẻ ... sinh hoạt` (loại trừ `bán buôn` / `công tơ thẻ` / `cho mục đích sinh hoạt`) và dùng `tiersByNum.TryAdd(...)` (first-match-wins) để bảng phụ phía sau không bao giờ ghi đè giá bán lẻ.
- Giao diện trang `Tiền điện` hiển thị đúng trạng thái `"Đã xác minh từ nguồn chính thức"` cùng dòng metadata `Hiệu lực: 01/11/2026 · VAT: 8% · Nguồn: cskh.evnspc.vn` (`billing_dark.png`, `billing_light.png`).

---

## 3. Thuật toán tích phân điện năng & Dự báo cuối tháng

1. **Tích phân không nội suy khoảng tắt máy:**
   - Khi khoảng cách giữa hai mẫu liên tiếp vượt ngưỡng, hệ thống ghi nhận vào bảng `energy_gaps` (thực tế có `21` khoảng nghỉ trong DB sau các lần tắt/bật test) và hiển thị dải đánh dấu xám `"Nghỉ / Tắt máy / Thiếu dữ liệu"` trên biểu đồ `Lịch sử` (`history_dark.png`), **không** cộng điện năng giả định trong thời gian tắt máy.
2. **Dự báo cuối tháng (`EnergyForecasterAndSimulator`):**
   - Dùng `ActiveDaysObserved` (số ngày thực tế có dữ liệu hợp lệ trong chu kỳ) thay cho ngày dương lịch (`19/31`) như V1.
   - Khi tổng giờ hợp lệ `< 24 giờ` và `< 2 ngày` (`validTelemetryHours = 4,431 h`, `validTelemetryDays = 1` tại thời điểm kiểm thử), hệ thống chủ động không xuất con số suy đoán mà hiển thị: `"Đang thu thập dữ liệu. Cần ít nhất 24 giờ hoặc 2 ngày có dữ liệu thực tế để dự báo chính xác."`
- Trên trang `Thiết bị`, chế độ `Cơ bản` rút gọn tên linh kiện thân thiện (`CPU`, `NVIDIA GeForce GTX 1050 Ti`) không lộ hậu tố kỹ thuật `(RAPL_0_PKG)` hay `(GPU Board)` nhưng vẫn giữ nguyên toàn bộ số đo phần cứng và độ tin cậy (`devices_dark.png`, `devices_light.png`).

---

## 4. Ma trận những phần CHƯA KIỂM CHỨNG THỰC TẾ (`NOT VERIFIED`)

| Hạng mục | Trạng thái | Lý do |
|---|---|---|
| **Đối chiếu công suất AC thực tế ngoài ổ cắm** | **NOT VERIFIED** | Không có wattmeter / ổ cắm đo AC vật lý tại bàn kiểm thử để đo sai số tổng AC của PSU `Generic 450W`. |
| **GPU AMD (`AdlxGpuProvider`) & Intel Arc (`IntelGpuProvider`)** | **NOT VERIFIED** | Máy test chỉ gắn NVIDIA GTX 1050 Ti; chỉ mới kiểm chứng biên dịch và unit test logic, chưa test phần cứng thật. |
| **Cảm biến LHM SuperIO / MSR nâng cao (quạt/điện áp bo mạch)** | **NOT VERIFIED** | Chế độ kiểm thử là `UserMode` không nâng quyền Admin/LocalSystem. |
| **Smart Meter (MQTT / HTTP / Shelly / Tapo / ESPHome / UPS HID / Digital PSU)** | **NOT VERIFIED** | Không có thiết bị đo thông minh vật lý trong mạng nội bộ. |
