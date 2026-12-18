# SENSOR_CAPABILITY_MATRIX.md — Ma trận Khả năng Cảm biến & Siêu dữ liệu Chuẩn hóa

**Phiên bản:** 1.0 (Milestone M4a — `WattScope.Hardware` + `WattScope.Telemetry`)

---

## 1. Quy tắc Chuẩn hóa Telemetry (`TelemetryNormalizer`)

Mọi mẫu dữ liệu từ `IHardwareSensorProvider` đi qua `ITelemetryNormalizer.Normalize(raw, sampleInterval, nowUtc)` trước khi vào `PowerEstimator` và `EnergyEngine`:

1. **Kiểm tra tính hợp lệ của `PowerWatts`:**
   - Giá trị `NaN`, `±Infinity`, `< 0.0 W`, hoặc `> 10,000.0 W` (mỗi thành phần) -> đặt `PowerWatts = null`, `Status = SensorStatus.Faulted`, `MeasurementType = MeasurementType.Unavailable`, `Confidence = ConfidenceInfo.None(...)`.
   - Không bao giờ tự động gán `0 W` cho cảm biến lỗi, mất kết nối hoặc không hỗ trợ.
2. **Kiểm tra độ trễ mẫu (`SampleAge` & `Stale`):**
   - `SampleAge = max(TimeSpan.Zero, nowUtc - sample.TimestampUtc)`.
   - Ngưỡng quá hạn: `StaleThreshold = max(5s, 3 * sampleInterval)`.
   - Nếu `Status == SensorStatus.Ok` và `SampleAge > StaleThreshold`, đánh dấu `Status = SensorStatus.Stale` để loại khỏi tổng `HardwareReported` trực tiếp và kích hoạt fallback hoặc ghi nhận khoảng thiếu.
3. **Bảo toàn Phân loại Đo lường (`MeasurementType`):**
   - Không bao giờ nâng hạng `Estimated` hoặc `UserConfigured` lên `HardwareReported`.
   - Bảo toàn nguyên vẹn `ConfidenceInfo` (`Score`, `Level`, `ErrorMarginPercent`, `Assumptions`) và `CalibrationVersion`.

---

## 2. Bảng Ánh xạ Trạng thái -> `SensorAvailability`

| `SensorStatus` | `MeasurementType` | `SensorAvailability` (Capability Matrix) | Hành vi trong `PowerEstimator` |
|---|---|---|---|
| `Ok` | `ExternalMeasured` | `Available` | Ưu tiên làm nguồn đo AC/toàn dàn chuẩn xác cao |
| `Ok` | `HardwareReported` | `Available` | Dùng trực tiếp (sau khi khử chồng lấn miền đo) |
| `Ok` | `Estimated` / `UserConfigured` | `EstimatedOnly` | Dùng làm giá trị ước tính có ghi nhận biên độ sai số |
| `RequiresAdmin` | `Unavailable` | `RequiresAdmin` | Chuyển sang provider không cần Admin hoặc mô hình ước tính |
| `Sleeping` | `Unavailable` | `Sleeping` | Giữ nguyên trạng thái ngủ (`0.3 W` cho HDD standby; `0 W` cho dGPU D3), tuyệt đối không đánh thức |
| `Unsupported` | `Unavailable` | `Unsupported` | Không dùng giá trị thô; dùng mô hình thành phần nếu áp dụng được |
| `Stale` / `Disconnected` / `Faulted` | Bất kỳ | `Error` | Loại khỏi tổng đo trực tiếp; ghi cảnh báo chẩn đoán |

---

## 3. Ma trận Cảm biến Chi tiết Theo Provider & Miền đo

| Provider (`Priority`) | Thành phần / Cảm biến | `ComponentCategory` | `MeasurementScope` | `MeasurementType` điển hình | `Confidence` / Sai số | Quy tắc chống cộng trùng (`PowerEstimator`) |
|---|---|---|---|---|---|---|
| `WindowsEnergyMeter` (`100`) | `RAPL_Package*_PKG` | `CpuPackage` | `CpuPackage` | `HardwareReported` | `High` (`±4%`) | Đã bao gồm `PP0` & `PP1` |
| `WindowsEnergyMeter` (`100`) | `RAPL_Package*_PP0` | `CpuCore` | `CpuCore` | `HardwareReported` | `High` (`±4%`) | **Loại trừ** khỏi `P_DC` khi `CpuPackage` hợp lệ |
| `WindowsEnergyMeter` (`100`) | `RAPL_Package*_PP1` | `CpuIGpu` | `CpuUncore` | `HardwareReported` / `Unsupported` | `High` / `None` | **Loại trừ** khỏi `P_DC` khi `CpuPackage` hợp lệ |
| `WindowsEnergyMeter` (`100`) | `RAPL_Package*_DRAM` | `CpuDram` | `CpuDram` | `HardwareReported` / `Unsupported` | `High` / `None` | Dùng thay mô hình ước tính RAM nếu khả dụng |
| `WindowsEnergyMeter` (`100`) | `Power Meter (*)` (ACPI PMI) | `SystemTotal` | `SystemDc` | `HardwareReported` | `High` (`±5%`) | Tham chiếu tổng hệ thống DC |
| `NvmlGpuProvider` (`95`) | NVIDIA GPU có shunt (`nvmlDeviceGetPowerUsage`) | `GpuBoard` | `GpuBoard` | `HardwareReported` | `High` (`±3%`) | Đã bao gồm `GpuCore`, `GpuVram`, `GpuFan` |
| `NvmlGpuProvider` (`95`) | NVIDIA GPU không shunt (`NVML_ERROR_NOT_SUPPORTED`, vd GTX 1050 Ti) | `GpuBoard` | `GpuBoard` | `Estimated` | `Medium` (`±20%`) | Giới hạn bởi `EnforcedPowerLimit`, không dùng raw TDP |
| `NvmlGpuProvider` (`95`) | NVIDIA dGPU đang D3 | `GpuBoard` | `GpuBoard` | `Unavailable` (`Sleeping`) | `None` | Không gọi NVML để tránh đánh thức GPU |
| `AdlxGpuProvider` (`90`) | AMD Radeon dGPU (`amdadlx64.dll` / `atiadlxx.dll`) | `GpuBoard` | `GpuBoard` | `HardwareReported` / `Unsupported` | `High` / `None` | Khớp trạng thái D3 trước khi gọi DLL |
| `IntelGpuProvider` (`85`) | Intel Integrated iGPU | `CpuIGpu` | `CpuUncore` | `Unavailable` (theo dõi `GPU Engine`) | `None` | Không cộng trùng với `CpuPackage` |
| `IntelGpuProvider` (`85`) | Intel Arc dGPU (`ControlLib.dll`) | `GpuBoard` | `GpuBoard` | `HardwareReported` / `Unsupported` | `High` / `None` | Hỗ trợ kiểm tra D3 |
| `DdcCiMonitorProvider` (`75`) | Màn hình qua `dxva2.dll` / WMI | `Monitor` | `MonitorAc` | `Estimated` (hoặc `UserConfigured`) | `Medium` (`±20–30%`) | Cộng vào `P_Monitors` (ngoài `P_DC`/`P_PC_AC`) |
| `LibreHardwareMonitor` (`70`) | CPU/GPU/MB/SuperIO/Fan/Storage/PSU/Battery | Đa dạng | Tương ứng | `HardwareReported` / `RequiresAdmin` | `High` (`±5%`) | `GpuFan` tách khỏi `CoolingFan`; kiểm tra standby HDD trước `Update()` |
| `WmiInventoryProvider` (`60`) | RAM (DDR3/4/5, MT/s), Mainboard, Storage, USB HID | `Ram`, `Motherboard`, `Storage*`, `PeripheralInternal` | `Component` | `Estimated` | `Medium`/`Low` (`±25–35%`) | Dùng khi không có cảm biến phần cứng trực tiếp |

---

## 4. Khóa `ExtraMetrics` Chuẩn giữa `Hardware` và `PowerEstimator`

- **GPU (`NvmlGpuProvider`, `AdlxGpuProvider`, `IntelGpuProvider`):**
  `gpu_utilization_pct`, `memory_utilization_pct`, `core_clock_mhz`, `max_boost_clock_mhz`, `memory_clock_mhz`, `clock_ratio`, `temperature_c`, `fan_speed_pct`, `enforced_power_limit_watts`, `nvml_power_supported`, `estimated_board_watts`.
- **RAM (`WmiInventoryProvider`):**
  `dimm_count`, `ddr_generation`, `memory_speed_mts`, `memory_gb`, `memory_utilization_pct`, `cpu_utilization_pct`.
- **Motherboard (`WmiInventoryProvider`):**
  `is_mobile`, `chipset_idle_watts`, `pcie_non_gpu_count`, `cpu_logical_cores`.
- **Storage (`WmiInventoryProvider`):**
  `disk_index`, `disk_active_ratio`, `is_hdd_sleeping`, `standby_watts`.
- **Monitor (`DdcCiMonitorProvider`):**
  `brightness_pct`, `brightness_measured`, `ddc_ci_supported`, `display_active`, `p_min_watts`, `p_max_watts`, `p_standby_watts`.
