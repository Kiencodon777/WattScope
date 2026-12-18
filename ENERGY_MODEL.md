# ENERGY_MODEL.md — Mô hình Công suất & Tích phân Điện năng WattScope

**Phiên bản:** 1.0  
**Module triển khai:** `WattScope.PowerEstimator`, `WattScope.EnergyEngine`, `WattScope.Calibration` (`net8.0`)

---

## 1. Nguyên tắc An toàn Đo lường (Measurement Integrity Invariants)

1. **Không tạo dữ liệu giả:** Không sinh giá trị công suất ngẫu nhiên trong runtime. Dữ liệu mô phỏng chỉ nằm trong `tests/WattScope.Tests/`.
2. **Không đồng nhất TDP với công suất thực:** TDP / PL1 / `power_limit_w` chỉ dùng làm cận trên (`upper bound`) hoặc tham số biên trong mô hình ước tính có kiểm soát.
3. **Không gán `0 W` cho cảm biến lỗi:** Mọi cảm biến `Faulted`, `Disconnected`, `Stale`, `RequiresAdmin`, hoặc có giá trị `NaN`/`Infinity`/`< 0`/`> 10.000 W` đều giữ `PowerWatts = null` và `MeasurementType = Unavailable`.
4. **Phân tách rõ nguồn dữ liệu:** Mọi giá trị đều mang nhãn `MeasurementType` (`ExternalMeasured`, `HardwareReported`, `Estimated`, `UserConfigured`, `Unavailable`) kèm `ConfidenceInfo` (`Score`, `Level`, `ErrorMarginPercent`, `Assumptions`).

---

## 2. Quy tắc Khử chồng lấn miền đo (`PowerBreakdownEstimator`)

### 2.1 CPU (`ComponentCategory.Cpu*`)
- Nếu có ít nhất một cảm biến `CpuPackage` hợp lệ theo `DeviceId` (ưu tiên `HardwareReported` hơn `Estimated`, sau đó theo `Confidence.Score`):
  - **Loại bỏ** `CpuCore` (`PP0`), `CpuUncore`, và `CpuIGpu` (`PP1`) thuộc cùng `DeviceId` (hoặc iGPU tích hợp có scope `CpuCore`/`CpuUncore`) để tránh cộng trùng miền nằm trong `CpuPackage`.
  - Nếu có nhiều provider cùng báo `CpuPackage` (ví dụ `WindowsEnergyMeter` RAPL và `LibreHardwareMonitor`), chỉ chọn 1 nguồn ưu tiên cao nhất và đưa các nguồn còn lại vào `ExcludedSensorIds` + `DeduplicationNotes`.
- `CpuDram`: Chỉ cộng vào `P_DC` khi không có cờ `included_in_pkg >= 0.5`. Khi `CpuDram` hoạt động, mẫu ước tính `Ram` sẽ bị loại khỏi tổng để tránh cộng trùng.

### 2.2 GPU (`ComponentCategory.Gpu*`)
- Nhóm theo từng `DeviceId`:
  - Nếu `GpuBoard` (TGP) hợp lệ (đo phần cứng hoặc ước tính có giới hạn trên qua `ExtraMetrics`), **loại bỏ** `GpuCore`, `GpuVram`, và `GpuFan` của `DeviceId` đó.
  - Nếu `GpuBoard` có nhiều provider, chọn nguồn có xếp hạng `MeasurementType` và `Confidence.Score` cao nhất.
- `GpuFan` luôn bị loại khỏi tổng làm mát hệ thống để không cộng trùng vào công suất quạt vỏ/AIO.

### 2.3 Ngoại vi & Màn hình
- **DC nội bộ (`P_DC`):** CPU (đã khử chồng lấn), RAM/DRAM, GPU (đã khử chồng lấn), Bo mạch chủ/VRM/PCIe, Lưu trữ (NVMe, SATA SSD, HDD), Quạt vỏ/Bơm AIO, Ngoại vi cấp nguồn từ PSU (`PeripheralInternal`).
- **Màn hình (`P_Monitors`):** Nguồn AC riêng, cộng sau PSU (`MonitorAc`).
- **Thiết bị ngoài (`P_External`):** Thiết bị cấp nguồn rời (`ExternalDevice`, `PeripheralExternal`, `Ups`), cộng sau PSU (`ExternalDeviceAc`).

---

## 3. Mô hình Ước tính Thành phần (`ComponentPowerModels`)

Áp dụng khi cảm biến công suất trực tiếp không khả dụng (`Unsupported` hoặc thiếu phần cứng đo), dựa trên tín hiệu phụ trợ thực tế từ `ExtraMetrics`:

| Thành phần | Công thức ước tính | Sai số (`ErrorMarginPercent`) | Ghi chú |
|---|---|---|---|
| **GPU (vd: GTX 1050 Ti thiếu shunt NVML)** | $P_{\text{est}} = P_{\text{idle}} + (P_{\text{limit}} - P_{\text{idle}})\cdot(0.65\cdot u_{\text{gpu}} + 0.35\cdot r_{\text{clk}})$ | `±20%` (`Medium`) | $P_{\text{limit}}$ là `power_limit_w` thực thi; kẹp trong $[P_{\text{idle}}, P_{\text{limit}}]$ |
| **RAM** | $P_{\text{ram}} = N_{\text{dimm}}\cdot(P_{\text{base}} + P_{\text{dyn}}\cdot s_{\text{clk}}\cdot u_{\text{mem}})$ | `±25%` (`Medium`) | DDR3 `(1.5 + 2.5u)`, DDR4 `(1.0 + 2.2u)`, DDR5 `(1.2 + 2.8u)` |
| **Bo mạch chủ / VRM / PCIe** | $P_{\text{mb}} = P_{\text{chipset}} + 0.08\cdot(P_{\text{cpu}} + P_{\text{ram}}) + 2.0\cdot N_{\text{pcie}}$ | `±30%` (`Low`) | $P_{\text{chipset}} = 12\text{ W}$ (Desktop) / $4\text{ W}$ (Mobile) |
| **NVMe SSD** | $\min(6.5,\ 0.8 + 3.5\cdot u_{\text{disk}})$ (`0.05 W` khi `Sleeping`) | `±30%` (`Medium`) | Không đánh thức ổ đang ngủ |
| **SATA SSD** | $0.5 + 2.0\cdot u_{\text{disk}}$ (`0.05 W` khi `Sleeping`) | `±30%` (`Medium`) | — |
| **HDD 3.5" / 2.5"** | 3.5": $4.5 + 3.0\cdot u_{\text{disk}}$ (`0.3 W` khi `Sleeping`); 2.5": $1.2 + 1.5\cdot u_{\text{disk}}$ (`0.2 W` khi `Sleeping`) | `±30%` (`Medium`) | Không phát lệnh quay đĩa khi `Sleeping` |
| **Quạt hệ thống** | $0.6 + 2.4\cdot r_{\text{rpm}}^{2.2}$ (mặc định `1.5 W` nếu thiếu RPM) | `±25%` (`Medium`) | Không tính quạt GPU |
| **Bơm AIO** | `ConfiguredAioPumpWatts` hoặc mặc định `4.5 W` | `±25%` (`Medium`) | Nhãn `UserConfigured` nếu cấu hình tay |
| **Ngoại vi PSU** | `1.0 W` (HID cơ bản) / `1.5 W` (RGB/USB hub) | `±35%` (`Low`) | — |
| **Màn hình (DDC/CI)** | $P_{\text{mon}} = P_{\text{min}} + (b/100)^{1.2}\cdot(P_{\text{max}} - P_{\text{min}})$ (`0.5 W` khi tắt) | `±20%` (`Medium`) / `±10%` hiệu chỉnh | Mặc định $P_{\text{min}}=12\text{ W}, P_{\text{max}}=38\text{ W}$ |

---

## 4. Đường cong Hiệu suất PSU `eta(L)` (`PsuEfficiencyModel`)

Hệ số tải:
$$L = \text{clamp}\left(\frac{P_{\text{DC}}}{P_{\text{PSU,rated}}},\ 0.01,\ 1.20\right)$$
Mặc định khi chưa cấu hình: **550 W — 80 PLUS Bronze** (`IsUserConfigured = false`, hiển thị rõ trong `DeduplicationNotes` và `OverallConfidence.Assumptions`).

Bảng nội suy tuyến tính từng đoạn `eta(L)` theo chuẩn 80 PLUS:

| Hạng PSU | L = 0.01 | L = 0.05 | L = 0.10 | L = 0.20 | L = 0.50 | L = 1.00 | L = 1.20 |
|---|---|---|---|---|---|---|---|
| `Uncertified` | 0.52 | 0.62 | 0.68 | 0.72 | 0.75 | 0.72 | 0.70 |
| `Standard80Plus` | 0.58 | 0.68 | 0.74 | 0.80 | 0.80 | 0.80 | 0.78 |
| `Bronze80Plus` *(Mặc định)* | 0.62 | 0.72 | 0.78 | 0.82 | 0.85 | 0.82 | 0.80 |
| `Silver80Plus` | 0.65 | 0.75 | 0.81 | 0.85 | 0.88 | 0.85 | 0.83 |
| `Gold80Plus` | 0.68 | 0.78 | 0.84 | 0.87 | 0.90 | 0.87 | 0.85 |
| `Platinum80Plus` | 0.70 | 0.80 | 0.86 | 0.90 | 0.92 | 0.89 | 0.87 |
| `Titanium80Plus` | 0.74 | 0.84 | 0.90 | 0.92 | 0.94 | 0.90 | 0.88 |

Chuyển đổi AC và tổng công suất:
$$P_{\text{PC\_AC}} = \frac{P_{\text{DC}}}{\eta(L)}, \qquad P_{\text{PSU\_Loss}} = P_{\text{PC\_AC}} - P_{\text{DC}}, \qquad P_{\text{Total}} = P_{\text{PC\_AC}} + P_{\text{Monitors}} + P_{\text{External}}$$

---

## 5. Ba Chế độ Vận hành & Quy tắc Smart Meter (`W` vs `VA`)

1. **`SoftwareEstimation`:** Tính $P_{\text{PC\_AC}}$ từ $P_{\text{DC}} / \eta(L)$ và cộng $P_{\text{Monitors}} + P_{\text{External}}$.
2. **`HardwareMeasurement`:**
   - Scope `WholeSetupAc`: Ổ cắm ngoài cung cấp trực tiếp $P_{\text{Total}}$ (`ExternalMeasured`); các cảm biến DC nội bộ chỉ dùng phân tích thành phần, **không** cộng chồng lên $P_{\text{Total}}$.
   - Scope `PcAc`: Ổ cắm ngoài cung cấp $P_{\text{PC\_AC}}$, sau đó cộng $P_{\text{Monitors}} + P_{\text{External}}$.
   - **Quy tắc `VA` vs `W`:** Không bao giờ đồng nhất `VA` với `W`. Nếu có `W` -> dùng `W` (`ExternalMeasured`); nếu chỉ có `VA` và `PF` -> $W = VA \cdot PF$ (`ExternalMeasured`); nếu chỉ có `VA` -> dùng $W = VA \cdot PF_{\text{assumed}}$ (mặc định `0.90`) gắn nhãn `Estimated`, hoặc `Unavailable` nếu người dùng tắt `AllowAssumedPowerFactor`.
3. **`HybridCalibration`:** Dùng đường cong `CalibratedPsuCurve` và hệ số `WorkloadScaleFactors` từ `WattScope.Calibration` để hiệu chỉnh sai số ước tính theo hồ sơ tác vụ (`Idle`, `Light`, `Work`, `Gaming`, `Render`, `Custom`).

---

## 6. Tích phân Điện năng & Bảo vệ Khoảng trống (`EnergyIntegrator`)

- **Đồng hồ đơn điệu (`Monotonic Clock`):** $\Delta t = (T_{\text{curr}} - T_{\text{prev}}) / \text{Stopwatch.Frequency}$, miễn nhiễm với đổi giờ Windows, NTP hay DST.
- **Tích phân hình thang:**
  $$\Delta E_{\text{kWh}} = \frac{P_{\text{prev}} + P_{\text{curr}}}{2} \times \frac{\Delta t_{\text{sec}}}{3\,600\,000}$$
  Áp dụng khi $\Delta t_{\text{sec}} \le \text{MaxGapSeconds}$ với $\text{MaxGapSeconds} = \max(15,\ 3 \times \text{SampleIntervalSeconds})$.
- **Bộ đếm năng lượng phần cứng / Smart Meter:**
  - Nếu `curr >= prev`: dùng trực tiếp $(\text{curr} - \text{prev}) / 1000$ (`HardwareCounter`).
  - Nếu `curr < prev` với `prev > 0.9 * wrapLimit` và `curr < 0.1 * wrapLimit`: tính tràn bộ đếm 32-bit (`CounterWrapped`).
  - Ngược lại: ghi nhận **counter reset** (`CounterResetDetected = true`), cập nhật mốc `prev = curr` (không cộng delta âm), và dùng tích phân hình thang cho bước hiện tại.
- **Chuyển trạng thái nguồn & Khôi phục sau Crash:**
  - `Suspend` -> `Resume`: phát sinh `EnergyGapRecord(SleepOrHibernate)`, tuyệt đối không kéo dài công suất trước khi ngủ.
  - `ReconcileStartupGap(lastPersistedUtc, startupUtc, hadCleanShutdown)`: phát sinh `ShutdownOrRestart` hoặc `CrashOrPowerLoss` khi khoảng trống vượt `MaxGapSeconds`.
- **Chính sách lấy mẫu (`SamplingPolicyHelper`):** `500ms`, `1s` (mặc định), `2s`, `5s`, `Adaptive` (`1s` hoạt động / `5s` nhàn rỗi), `LowPower` (`5s`).
