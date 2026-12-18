# WattScope – PC Energy Monitor: Accuracy & Uncertainty Report (`ACCURACY_REPORT.md`)

**Report Date:** 2026-12-18  
**Reference Hardware Profile:** 11th Gen Intel Core i5-11400F + NVIDIA GeForce GTX 1050 Ti (75 W bus-powered, no shunt) + 2× 8 GB DDR4-3200 + ASUSTeK PRIME H510M-K R2.0 + 3× SATA/HDD + MSI MP223 (DDC/CI).

---

## 1. Calculation Exactness (Verified)

| Domain | Verification Method | Verified Accuracy |
|---|---|---|
| **Energy Integration (`WattScope.EnergyEngine`)** | Automated `EnergyEngineTests` (constant power `100W×10h`..`300W×8h`, linear variable profile across irregular intervals `0.5s–5.0s`, counter wrap/reset) | **Exact** (`< 10^-9 kWh` floating-point tolerance against analytical trapezoid integral). Zero extrapolation across Sleep/Crash gaps. |
| **EVN Billing & Reconciliation (`WattScope.BillingEngine`)** | Automated `BillingEngineTests` (`FixedRate`, EVN `2892/QĐ-BCT` `0/100/200/400/700/1000 kWh`, `MidpointRounding.AwayFromZero`, mid-cycle split, `HouseholdIncremental`, Largest Remainder daily attribution) | **Exact** (`0 VNĐ` rounding error; `SUM(daily) == cycle_total` with **0 VNĐ drift**). |
| **Hybrid Calibration Math (`WattScope.Calibration`)** | Automated `PowerEstimatorAndScenarioTests` (external AC vs `P_DC` curve fit + post-curve workload residual) | Converges within **`<= 1.0%`** on calibrated workload pairs after M2 double-scaling fix. |
| **App Energy Conservation (`WattScope.Analytics`)** | Automated `DatabaseAndAnalyticsTests` | Exact conservation: `sum(Apps) + SystemBackground + Unallocated == P_PC_AC` (`< 10^-9 W`). |
| **DB Downsampling Conservation (`WattScope.Database`)** | Automated `DatabaseAndAnalyticsTests` | Exact preservation of `SUM(energy_wh)` and `SUM(cost_vnd)` across `raw -> minute -> hour -> day` rollups. |

---

## 2. Per-Component Telemetry Uncertainty & Error Bounds

Every reading emitted by WattScope carries `MeasurementType` and `ConfidenceInfo` so estimated values are never presented as direct measurements:

| Component / Source | Measurement Type on Reference Host | Expected Error Margin | Key Technical Assumptions & Limitations |
|---|---|---|---|
| **CPU Package (`WindowsEnergyMeter` `RAPL_Package0_PKG`)** | `HardwareReported` (`High`) | **±4% – 5%** | Intel RAPL silicon energy counters read non-Admin via Windows EMI; excludes external VRM losses. Sub-domains (`PP0`, `PP1`) deduplicated. |
| **GPU (`NvmlGpuProvider` GTX 1050 Ti)** | `Estimated` (`Medium`) | **±15% – 25%** | GTX 1050 Ti lacks an onboard power shunt (`NVML_ERROR_NOT_SUPPORTED`). Uses `P_idle + (P_limit - P_idle) * (0.65 * util + 0.35 * clock_ratio)` capped by `EnforcedPowerLimit` (`75 W`), never raw TDP. GPUs with physical NVML/ADLX shunts report `HardwareReported` (`±3% – 5%`). |
| **RAM (`2× DDR4-3200`)** | `Estimated` (`Medium`) | **±25%** | `RAPL_Package0_DRAM` is fused/inactive (`0 mW`) on desktop i5-11400F; uses DIMM count, DDR generation, speed scaling, and memory utilization. |
| **Motherboard / Chipset / VRM / PCIe** | `Estimated` (`Low`) | **±30%** | `12 W` desktop chipset baseline + `0.08 * (P_cpu + P_ram)` VRM loss + `2.0 W * non_gpu_pcie`. Varies significantly by motherboard VRM efficiency and RGB/fan headers. |
| **Storage (2× HDD + 1× SATA SSD)** | `Estimated` (`Medium`) | **±30%** | Activity-scaled idle/active model via `PhysicalDisk` counters without waking standby drives (`Sleeping` HDD modeled at `0.3 W` / `0.2 W`). |
| **PSU Efficiency Curve (`eta(L)`)** | `Estimated` (`Medium`) | **±5% – 12%** | Defaults to generic `550 W 80 PLUS Bronze` curve (`80.22% @ 15.5%` load observed live) until user configures PSU wattage/tier or runs `HybridCalibration`. |
| **Monitor (`MSI MP223` via DDC/CI)** | `Estimated` (`Medium`) | **±20%** | Reads live brightness (`100%`) via `dxva2.dll` onto default `12–38 W` 24–27" LCD curve (`38.0 W` observed); accuracy improves to `±10%` after user min/max calibration. |
| **External Smart Meter (`HardwareMeasurement` mode)** | `ExternalMeasured` (`High`) | **±1% – 3%** (meter spec) | **NOT VERIFIED physically** on this host (no external meter attached). When `VA`-only is reported without `W` or `PF`, WattScope either estimates via assumed `PF` (`Estimated`) or marks `Unavailable` — never equates `VA = W`. |

---

## 3. End-to-End Accuracy Summary & Honest Scope Boundary

- **Software Estimation Mode (Uncalibrated Reference Host):** Total system AC draw (`P_Total = 144.54 W` observed at idle/light load) combines `HardwareReported` CPU RAPL (`20.76 W`), bounded `Estimated` GPU (`29.68 W`), estimated RAM/MB/Disk/USB (`35.02 W`), generic Bronze PSU loss (`21.08 W`), and DDC/CI monitor (`38.00 W`), yielding an overall weighted confidence score of **`0.683` (`Medium`, `±20%` composite error band)**.
- **Physical Ground-Truth Comparison:** **NOT VERIFIED** — comparison against a calibrated physical AC power analyzer / smart plug across idle, browsing, gaming, and render workloads remains pending physical hardware availability.
- **EVN Tariff Verification Status:** Built-in `EVN-2892-QD-BCT-2026-11-01` seed (`1,901 / 2,289 / 2,894 / 3,456 / 3,844 đ/kWh`, `8% VAT`) is explicitly tagged `EmbeddedReferenceSeed (VerifiedFromOfficialWeb = false)` until live HTTPS confirmation succeeds.
