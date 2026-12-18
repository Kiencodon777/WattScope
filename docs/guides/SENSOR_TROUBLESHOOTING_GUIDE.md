# SENSOR_TROUBLESHOOTING_GUIDE.md — Hướng dẫn Khắc phục Lỗi Cảm biến (WattScope)

Hướng dẫn này giúp chẩn đoán và xử lý các trạng thái cảm biến phổ biến trên trang **Diagnostics (Chẩn đoán cảm biến)** của WattScope.

---

## 1. Cảm biến hiển thị `RequiresAdmin` (Yêu cầu quyền)

- **Nguyên nhân:** Các cảm biến mức thấp như thanh ghi CPU MSR, SuperIO trên bo mạch chủ (tốc độ quạt, điện áp VRM) trong `LibreHardwareMonitor` cần quyền `LocalSystem` / Administrator, hoặc bị **Memory Integrity (HVCI)** chặn nạp driver `WinRing0`.
- **Giải pháp đúng (An toàn):**
  1. **Không tắt Secure Boot, Memory Integrity (HVCI) hay Windows Defender.**
  2. Kiểm tra cảm biến `WindowsEnergyMeter`: trên Windows 10/11 Intel (và một số AMD), `RAPL_Package0_PKG` hoạt động bình thường mà **không cần quyền Admin**.
  3. Nếu muốn đọc thêm quạt/SuperIO trên bo mạch chủ, cài đặt và chạy **WattScope Windows Service** (`WattScopeService`, chạy dưới `LocalSystem`) từ màn hình Cài đặt hoặc Installer. Nếu HVCI bật chế độ chặt khiến `WinRing0` vẫn bị chặn, WattScope tự động dùng mô hình ước tính chuẩn hóa mà không gây màn hình xanh hay cảnh báo bảo mật.

---

## 2. GPU NVIDIA hiển thị `EstimatedOnly` (Ví dụ: GeForce GTX 1050 Ti)

- **Nguyên nhân:** Một số card đồ họa ≤ 75 W cấp nguồn qua khe PCIe (như GTX 1050 / 1050 Ti, một số laptop/GTX đời cũ) không có điện trở shunt đo công suất trên bo mạch. Khi gọi `nvmlDeviceGetPowerUsage`, driver NVIDIA trả về `NVML_ERROR_NOT_SUPPORTED` (`[N/A]` trong `nvidia-smi`).
- **Cách WattScope xử lý:**
  - Tuyệt đối không hiển thị `0 W` giả tạo và không gán cứng mức TDP `75 W`.
  - Chuyển sang mô hình ước tính có giới hạn trên `EnforcedPowerLimit`, kết hợp mức tải GPU (`gpu_utilization_pct`) và tỷ lệ xung nhịp (`core_clock_mhz / max_boost_clock_mhz`) với nhãn rõ ràng `Estimated (±20%)`.
- **Khuyến nghị:** Để đo công suất thực tế ở đầu ổ cắm cho các cấu hình không có shunt GPU, kết hợp thêm **Ổ cắm thông minh** (Smart Meter) và bật **Hybrid Calibration**.

---

## 3. GPU thứ cấp hoặc Ổ cứng HDD hiển thị `Sleeping`

- **Nguyên nhân:** Laptop Optimus / hệ thống đa GPU đưa dGPU về trạng thái ngủ `D3`, hoặc ổ cứng HDD cơ quay chậm/dừng đĩa (`Standby 0x00`).
- **Tại sao đây là hành vi mong muốn:** WattScope kiểm tra thụ động qua `DEVPKEY_Device_PowerData` và `IOCTL_STORAGE_CHECK_POWER_MODE` trước khi đọc cảm biến sâu. Nhờ đó thiết bị không bị đánh thức mỗi giây, tiết kiệm điện và bảo vệ tuổi thọ đầu từ HDD.
- **Khi thiết bị thức dậy:** Ngay khi có tác vụ 3D/Compute hoặc đọc ghi ổ đĩa, cảm biến tự động chuyển về `Available` / `EstimatedOnly` trong chu kỳ kế tiếp.

---

## 4. Cảm biến hiển thị `Stale` hoặc `Disconnected` (Driver Reset / TDR / Tháo nóng thiết bị)

- **Nguyên nhân:**
  - Driver GPU vừa reset (TDR — `NVML_ERROR_GPU_IS_LOST`), hoặc người dùng vừa cắm/rút màn hình, ổ đĩa rời USB, eGPU.
  - Chu kỳ phản hồi của một nguồn dữ liệu vượt quá `max(5 giây, 3 × SampleInterval)`.
- **Cách khắc phục:**
  1. Đối với TDR GPU: `NvmlGpuProvider` tự động đóng handle cũ, áp dụng backoff (`2s -> 4s -> 8s -> 30s`) và tự khởi tạo lại NVML khi driver ổn định.
  2. Đối với thay đổi phần cứng nóng: Bấm nút **Quét lại phần cứng (Refresh Topology)** trong trang **Diagnostics**, hoặc đợi tối đa 30 giây để dịch vụ tự đồng bộ qua `WM_DEVICECHANGE` / vòng kiểm tra PnP thụ động.
  3. Cập nhật driver NVIDIA / AMD Adrenalin / Intel Graphics lên bản ổn định mới nhất nếu lỗi TDR lặp lại liên tục.

---

## 5. Độ sáng màn hình DDC/CI không đọc được (`Brightness unavailable`)

- **Nguyên nhân:**
  - Tính năng **DDC/CI** đang bị tắt trong menu OSD vật lý của màn hình.
  - Màn hình kết nối qua một số hub USB-C / bộ chuyển đổi HDMI-VGA không truyền lệnh I2C DDC/CI, hoặc là màn hình tích hợp laptop (eDP — dùng WMI thay DDC/CI).
- **Cách khắc phục:**
  1. Mở menu OSD trên màn hình rời -> tìm mục **DDC/CI** -> chuyển sang **On / Enabled**.
  2. Hoặc vào trang **Calibration / Settings -> Monitors** trong WattScope để nhập công suất tối thiểu (`P_min`), công suất tối đa (`P_max`) theo thông số thực tế hoặc số đo ổ cắm thông minh của màn hình đó.

---

## 6. Cảm biến hiển thị `Faulted` (`NaN` / Âm / Vượt quá 10.000 W)

- **Nguyên nhân:** Thanh ghi phần cứng hoặc driver trả về giá trị nhiễu/tràn số học (`NaN`, `Infinity`, số âm hoặc > 10.000 W).
- **Xử lý:** `TelemetryNormalizer` tự động loại bỏ giá trị lỗi (`PowerWatts = null`, `Status = Faulted`) để không làm sai lệch biểu đồ kWh và hóa đơn tiền điện. Nếu lỗi xảy ra thường xuyên sau khi cập nhật BIOS/driver, kiểm tra mục **Diagnostics -> Export Diagnostic Log** để xem provider gây lỗi cụ thể.
