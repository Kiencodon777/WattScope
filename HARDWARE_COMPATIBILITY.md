# HARDWARE_COMPATIBILITY.md — Ma trận Tương thích Phần cứng & Cảm biến (WattScope)

**Phiên bản:** 1.0 (Milestone M4a)  
**Nền tảng mục tiêu:** Windows 10 / Windows 11 64-bit (`win-x64`, `.NET 8.0 LTS`)

---

## 1. Nguyên tắc Tương thích Cốt lõi

1. **Không yêu cầu tắt bảo mật:** WattScope hoạt động hoàn chỉnh khi bật **Secure Boot**, **Memory Integrity (HVCI)** và **Windows Defender**. Không đóng gói hoặc cài đặt driver kernel tự ký.
2. **Hỗ trợ cả Chế độ Không Quyền Admin (`Admin = False`) lẫn Windows Service (`LocalSystem`):**
   - `WindowsEnergyMeterProvider`, `NvmlGpuProvider`, `AdlxGpuProvider`, `IntelGpuProvider`, `DdcCiMonitorProvider`, `WmiInventoryProvider` chạy đầy đủ không cần quyền Administrator.
   - `LibreHardwareMonitorProvider` tự động đọc được cảm biến GPU/Battery/PSU HID ở user-mode và mở rộng sang CPU MSR / SuperIO / Motherboard khi chạy dưới Windows Service (`LocalSystem`) với chính sách HVCI tương thích; nếu bị chặn hoặc thiếu quyền, tự động báo `SensorStatus.RequiresAdmin` mà không bao giờ crash.
3. **Chính sách Không Đánh Thức (Zero Wake-Up Policy):**
   - **Secondary dGPU (Optimus / MUXless):** Trước khi gọi `nvml.dll`, `amdadlx64.dll` hoặc `ControlLib.dll`, `PassivePowerStateProbe` kiểm tra `CM_Get_DevNode_Property(DEVPKEY_Device_PowerData)` và `GPU Engine` performance counters. Nếu GPU ở trạng thái `D3`, provider xuất `SensorStatus.Sleeping` và bỏ qua truy vấn vendor.
   - **HDD cơ ở trạng thái Standby:** Trước khi cho LHM đọc SMART/nhiệt độ ổ đĩa, `PassivePowerStateProbe` kiểm tra `PhysicalDisk` và `DeviceIoControl(IOCTL_STORAGE_CHECK_POWER_MODE)`. Nếu trả `0x00` (Standby/Sleep), ổ đĩa được gắn nhãn `SensorStatus.Sleeping` mà không gửi lệnh ATA `IDENTIFY`.

---

## 2. Hỗ trợ Theo Thành phần Phần cứng

| Thành phần | Hãng / Dòng phần cứng | Provider chính & Fallback | Quyền cần thiết | Ghi chú kỹ thuật & Giới hạn |
|---|---|---|---|---|
| **CPU (Intel)** | Core 2nd Gen (Sandy Bridge) trở lên (Core 10–14th, Core Ultra) | 1. `WindowsEnergyMeterProvider` (`RAPL_Package0_PKG/PP0/PP1/DRAM`)<br>2. `LibreHardwareMonitorProvider` (MSR)<br>3. `WmiInventoryProvider` (tải CPU) | **Không cần Admin** (với Windows Energy Meter) | `PKG` đã bao gồm `PP0` (Cores) và `PP1` (iGPU/Uncore). Các CPU dòng F (vd: `i5-11400F`) không có iGPU nên `PP1` trả `0 mW / 0 pWh` -> gắn nhãn `Unsupported` (không gán `0 W`). |
| **CPU (AMD)** | Ryzen 1000–9000, Threadripper, EPYC | 1. `WindowsEnergyMeterProvider` (khi AMD PPM/EMI hỗ trợ)<br>2. `LibreHardwareMonitorProvider` (SMU/SVI2/SVI3)<br>3. `WmiInventoryProvider` | Windows Energy Meter: Không cần; LHM MSR/SMU: **Service / Admin** | Nếu HVCI chặn WinRing0 và Windows Energy Meter không xuất hiện trên bo mạch cụ thể, `PowerEstimator` chuyển sang mô hình ước tính có biên độ sai số minh bạch. |
| **GPU (NVIDIA)** | GeForce GTX 900/10/16, RTX 20/30/40/50, Quadro/RTX Workstation | 1. `NvmlGpuProvider` (`nvml.dll` runtime load)<br>2. `LibreHardwareMonitorProvider`<br>3. `GPU Engine` counters | **Không cần Admin** | Card có mạch shunt (GTX 16xx, RTX 20/30/40/50, nhiều GTX 1060+): `HardwareReported`. Card ≤75W không có shunt (xác minh thực tế trên **GTX 1050 Ti**): `nvmlDeviceGetPowerUsage` trả `NVML_ERROR_NOT_SUPPORTED` -> `NvmlGpuProvider` tính mô hình giới hạn bởi `EnforcedPowerLimit` (`Estimated`, ±20%, **không bao giờ** báo `0 W` hay dùng TDP làm công suất thực). |
| **GPU (AMD)** | Radeon RX 5000/6000/7000/9000 (ADLX), RX 400/500/Vega (ADL2), APU Radeon Graphics | 1. `AdlxGpuProvider` (`amdadlx64.dll` / `atiadlxx.dll`)<br>2. `LibreHardwareMonitorProvider`<br>3. `GPU Engine` counters | **Không cần Admin** | Tách biệt APU iGPU (`CpuIGpu` / `CpuUncore`) khỏi dGPU (`GpuBoard`) để không cộng trùng với CPU Package. |
| **GPU (Intel)** | Intel UHD / Iris Xe / Arc Graphics (iGPU) & Arc A/B-series (dGPU) | 1. `IntelGpuProvider` (`ControlLib.dll` IGCL + `GPU Engine`)<br>2. `WindowsEnergyMeterProvider` (`PP1`) | **Không cần Admin** | iGPU gắn phạm vi `CpuUncore` để khử chồng lấn khi `CpuPackage` hoạt động. |
| **RAM** | DDR3, DDR4, DDR5 (mọi cấu hình DIMM) | 1. `WindowsEnergyMeterProvider` (`RAPL_Package0_DRAM` nếu khả dụng)<br>2. `WmiInventoryProvider` (`Win32_PhysicalMemory`) | **Không cần Admin** | Khi `DRAM` RAPL không có trên desktop (vd: i5-11400F trả `0 mW / 0 pWh`), ước tính theo số thanh, thế hệ DDR, MT/s và mức sử dụng RAM (±25%). |
| **Lưu trữ** | NVMe SSD, SATA SSD, HDD 3.5" / 2.5", USB External | `WmiInventoryProvider` (`MSFT_PhysicalDisk` + `Win32_DiskDrive` + `PhysicalDisk` counters) + `LibreHardwareMonitorProvider` | **Không cần Admin** | Phân loại chính xác SSD vs HDD qua `MSFT_PhysicalDisk.MediaType` & `BusType`. Kiểm tra standby trước khi đọc sâu. |
| **Màn hình** | Màn hình rời (DDC/CI HDMI/DP) & Laptop eDP | `DdcCiMonitorProvider` (`dxva2.dll` + `WmiMonitorID` + `WmiMonitorBrightness`) | **Không cần Admin** | Tự động đọc độ sáng DDC/CI hoặc WMI panel để tính công suất hiển thị và phát hiện trạng thái tắt màn hình (`0.5 W` standby). |
| **Bo mạch chủ / Quạt / AIO** | SuperIO (ITE/Nuvoton/Winbond), Quạt PWM, Bơm AIO | `LibreHardwareMonitorProvider` (khi Service/Admin khả dụng) + `WmiInventoryProvider` | SuperIO RPM: **Service / Admin** | Quạt GPU được tách riêng sang `GpuFan` để không cộng trùng với `CoolingFan` hệ thống. |
| **PSU / UPS / Ổ cắm thông minh** | USB HID UPS (`0x84`/`0x85`), PSU kỹ thuật số, Shelly, Tapo, Home Assistant, ESPHome, MQTT | `WattScope.SmartMeter` + `LibreHardwareMonitorProvider` | **Không cần Admin** | Tách biệt rõ `W` (Active Power) và `VA` (Apparent Power); hỗ trợ `WholeSetupAc` (không cộng trùng phần cứng nội bộ). |

---

## 3. Kết quả Xác minh Thực tế Trên Máy Tham chiếu (2026-12-18)

- **Hệ điều hành:** Windows 11 Pro `10.0.26200` x64 (`Admin: False`)
- **CPU:** 11th Gen Intel Core i5-11400F @ 2.60 GHz
  - `WindowsEnergyMeterProvider` đọc thành công `RAPL_Package0_PKG` và `RAPL_Package0_PP0` (`HardwareReported`, không cần Admin).
  - `RAPL_Package0_PP1` và `RAPL_Package0_DRAM` trả `0 mW / 0 pWh` -> được chuẩn hóa thành `SensorStatus.Unsupported` (`PowerWatts = null`).
- **GPU:** NVIDIA GeForce GTX 1050 Ti (Driver `32.0.15.8266`, `C:\Windows\System32\nvml.dll`)
  - `nvmlDeviceGetPowerUsage` trả `NVML_ERROR_NOT_SUPPORTED`; `EnforcedPowerLimit = 75.0 W`, xung nhịp & nhiệt độ & tải GPU đọc đầy đủ -> phân loại `MeasurementType.Estimated`, `Confidence = Medium (±20%)`.
- **RAM:** 2× 8 GB DDR4-3200 (`SMBIOSMemoryType = 26`) -> `Estimated` (±25%).
- **Lưu trữ:** `ST3500312CS` (HDD, `MediaType=3`), `TEAM T253LE240G` (SATA SSD, `MediaType=4`), `WDC WD800JD-75MSA3` (HDD) -> phân loại đúng SSD vs HDD và kiểm tra standby an toàn.
