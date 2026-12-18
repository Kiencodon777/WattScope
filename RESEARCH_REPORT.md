# RESEARCH_REPORT.md — Đánh giá Công nghệ Đo Điện năng & Cảm biến trên Windows 10/11 64-bit

**Dự án:** WattScope – PC Energy Monitor  
**Mục tiêu nền tảng:** Windows 10 / Windows 11 64-bit (`win-x64`, .NET 8.0 LTS)  
**Trạng thái:** Hoàn thành giai đoạn Nghiên cứu R1 (Baseline cho M1–M7)  

---

## 1. Phạm vi & Tiêu chí Đánh giá

Báo cáo này đánh giá toàn diện các công nghệ, API, thư viện và chuẩn thiết bị phục vụ thu thập telemetry công suất và năng lượng trên Windows 10/11 64-bit theo 11 tiêu chí bắt buộc:
1. **Khả năng tương thích (Compatibility):** Windows 10/11 x64, Intel/AMD/NVIDIA, môi trường bật Secure Boot & Memory Integrity (HVCI).
2. **Độ chính xác (Accuracy):** Sai số thực tế so với công suất thực (W) hoặc năng lượng tích lũy (Wh/kWh), nguy cơ chồng lấn miền đo hoặc thiếu shunt.
3. **Phạm vi đo (Scope):** CPU Package/Core/iGPU/DRAM, GPU Board/Core/VRAM, Bo mạch chủ/VRM, Lưu trữ, Quạt, Ngoại vi, Màn hình, PSU AC, Toàn bộ hệ thống.
4. **Độ trễ (Latency):** Thời gian một chu kỳ poll không chặn luồng (ms).
5. **CPU / RAM Overhead:** Chi phí nền ở chu kỳ 1s.
6. **Quyền Admin (Privilege):** Chạy được dưới user thường (`Admin = False`) hay bắt buộc Elevated / LocalSystem.
7. **Chạy nền (Background Execution):** Khả năng chạy ổn định trong Session 0 (Windows Service) lẫn User-Mode daemon.
8. **An toàn hệ thống (Security / Safety):** Không đánh thức GPU/HDD đang nghỉ, không xung đột anti-cheat, không cần tắt HVCI/Secure Boot, không ship driver kernel chưa ký.
9. **Giấy phép (License — Open-Source & Commercial):** Khả năng tích hợp, phân phối lại (open-source lẫn thương mại).
10. **Bảo trì dài hạn (Long-term Maintenance):** Cộng đồng, tần suất cập nhật, khả năng thay thế khi OS/driver thay đổi.

---

## 2. Ma trận So sánh Tổng hợp Công nghệ Cảm biến Phần cứng & OS

| Công nghệ / Dự án | Tương thích Win10/11 | Độ chính xác | Phạm vi đo | Độ trễ poll | Overhead (1s) | Cần Admin? | Chạy nền Service? | An toàn / HVCI / Wake-up | Giấy phép | Bảo trì & Quyết định cho WattScope |
|---|---|---|---|---|---|---|---|---|---|---|
| **LibreHardwareMonitorLib (0.9.6)** | Rất cao (Intel/AMD/NV/SuperIO/NVMe/SMART) | Cao trên CPU/GPU có cảm biến; một số main/laptop bị giới hạn | CPU, GPU, MB/VRM, Fan, Storage, Battery | 10–45 ms (tùy số node) | Thấp (~0.2–0.5% CPU, ~15–25 MB RAM) | Một số cảm biến (MSR/WinRing0) cần Admin; NVML/ADLX/Battery không cần | Có (cần xử lý cẩn thận WinRing0 trên HVCI) | **Cảnh báo:** WinRing0 có thể bị HVCI/Defender chặn ở user-mode; SMART có thể đánh thức HDD standby nếu không kiểm tra trước | **MPL-2.0** (cho phép dùng thương mại/đóng gói khi giữ nguyên file MPL không sửa hoặc công khai phần sửa) | **CHỌN (Primary có điều kiện):** Dùng nguyên bản NuGet `0.9.6`, bọc lớp bảo vệ non-waking HDD/GPU và fallback an toàn khi WinRing0 bị chặn |
| **OpenHardwareMonitor** | Cũ (thiếu CPU/GPU/chipset mới sau 2020) | Trung bình/Thấp trên phần cứng mới | CPU, GPU, Fan, Storage | 15–50 ms | Thấp | Tương tự LHM (WinRing0 cũ) | Có | Driver WinRing0 cũ lỗi thời, thiếu hỗ trợ Ryzen 7000/9000, Intel 12–14th, RTX 40/50 | **MPL-2.0** | **LOẠI:** Đã ngừng phát triển thực chất; LibreHardwareMonitor là nhánh kế thừa tích cực |
| **HWiNFO (SDK / Shared Memory / Portable CLI)** | Rất cao | Rất cao (tham chiếu chuẩn công nghiệp) | Toàn diện nhất | ~50–200 ms qua Shared Memory | Trung bình (phải chạy tiến trình HWiNFO riêng) | Đọc Shared Memory không cần; chính HWiNFO cần quyền cài đặt driver riêng | Phức tạp (Shared Memory Session 0 <-> User session cần cấu hình) | Driver signed chính thức của REALiX, nhưng **bản quyền đóng** | **Proprietary / Commercial SDK** (chỉ miễn phí dùng cá nhân phi thương mại; tích hợp SDK cần cấp phép thương mại) | **LOẠI làm lõi mặc định:** Không phân phối kèm nhị phân/SDK trái phép. Có thể xem xét adapter tùy chọn nếu người dùng tự cài HWiNFO ngoài (opt-in), không tích hợp SDK |
| **GPU-Z / HWMonitor** | Cao (ứng dụng độc lập) | Cao (GPU-Z có công cụ PCIe/Board sensor tốt) | GPU-Z: GPU; HWMonitor: CPU/GPU/MB | N/A (không có API phân phối lại chính thức miễn phí) | N/A | Cần quyền cài driver nội bộ (CPUID/TechPowerUp) | Không phải SDK nhúng | Đóng gói độc quyền, cấm trích xuất/nhúng trái phép | **Proprietary Freeware** (cấm phân phối lại / reverse SDK) | **LOẠI:** Không sử dụng hoặc nhúng dưới mọi hình thức |
| **Intel RAPL & Windows Energy Meter (`\Energy Meter(*)`)** | Win10/11 (Intel Sandy Bridge+, một số AMD qua driver Energy Meter Windows) | Cao đối với miền silicon (`PKG`, `PP0`, `PP1`, `DRAM`); thực nghiệm trên i5-11400F chạy tốt | `RAPL_Package0_PKG`, `PP0`, `PP1`, `DRAM`, `_Total` | **< 2 ms** (Performance Counter) | **Rất thấp (< 0.05% CPU)** | **Không cần Admin** (đã xác minh live `Admin=False` trên Win11 26200) | **Có (100% native Windows)** | Tuyệt đối an toàn, không driver ngoài, tương thích Secure Boot & HVCI 100%, không wake dGPU/HDD | **Windows OS API (MIT wrapper)** | **CHỌN (Primary số 1 cho CPU/RAPL):** Không cần Admin, độ trễ cực thấp, miễn nhiễm HVCI |
| **NVIDIA NVML (`nvml.dll`)** | Tất cả GPU NVIDIA có driver Game Ready/Studio/Quadro | **Rất cao** trên GPU có shunt (GTX 16xx/RTX 20/30/40/50); **Không hỗ trợ shunt** trên một số card ≤75W (vd: GTX 1050 Ti trả `NVML_ERROR_NOT_SUPPORTED`) | Board Power (TGP), Power Limit, Temp, Fan, Clocks, Util | **1–4 ms** (P/Invoke trực tiếp) | **Rất thấp (< 0.05% CPU)** | **Không cần Admin** | **Có** | Cần kiểm tra trạng thái D3 qua SetupAPI trước khi gọi `nvmlDeviceGetPowerUsage` để không đánh thức dGPU đang ngủ trên laptop Optimus | **NVIDIA Proprietary Runtime DLL** (có sẵn tại `System32\nvml.dll` do driver NVIDIA cung cấp, P/Invoke chuẩn công khai API header) | **CHỌN (Primary cho GPU NVIDIA):** Gọi `NativeLibrary.TryLoad("nvml.dll")` từ hệ thống, KHÔNG đóng gói lại DLL; fallback sang mô hình ước lượng có giới hạn `EnforcedPowerLimit` khi trả `NOT_SUPPORTED` |
| **AMD ADLX (`amdadlx64.dll`) & SVI2/SVI3 / ADL** | GPU AMD Radeon RX 5000/6000/7000/9000 (ADLX), cũ hơn (ADL `atiadlxx.dll`); CPU Ryzen (SMU/SVI2/SVI3 qua RAPL/LHM) | Cao (TBP/ASIC Power trên RX 6000+); SVI2/SVI3 telemetry trên Ryzen chính xác cao ở mức socket/core | GPU TBP, Core/Hotspot, Clock, Util; CPU Package/Core | 2–8 ms | Rất thấp | ADLX không cần Admin; đọc trực tiếp MSR SVI2/SVI3 trên CPU cần quyền kernel/Admin | ADLX: Có; MSR: Cần Service | Kiểm tra D3 trước khi gọi ADLX. Không ship driver MSR tự chế; dùng Windows Energy Meter hoặc LHM Service | **MIT (ADLX SDK headers)** / runtime DLL của AMD Adrenalin | **CHỌN (Primary cho GPU AMD):** Runtime probe `amdadlx64.dll` -> fallback `atiadlxx.dll` -> fallback `GPU Engine` + LHM |
| **Windows E3 / Power Meter / Perf Counters / WMI / ETW / ACPI** | Win10/11 64-bit native | `\Power Meter(*)`: chính xác khi máy có phần cứng ACPI PMI (laptop/server); `GPU Engine` & `Process`: chính xác cho tỷ trọng phân bổ | Toàn hệ thống (nếu có ACPI PMI), CPU/GPU/Disk/RAM per-process | 1–10 ms | Rất thấp (PerfCounter/ETW dùng khéo) | **Không cần Admin** | **Có** | 100% Microsoft API, an toàn tuyệt đối, không đánh thức thiết bị | **Microsoft Windows SDK (MIT code)** | **CHỌN (Lõi hệ thống):** Dùng `Energy Meter`, `Power Meter`, `GPU Engine`, `PhysicalDisk`, `Process` làm xương sống non-Admin và App Profiler |
| **PMBus / USB HID Power Device / PSU kỹ thuật số** | Các nguồn Corsair AXi/HXi/RMi, ASUS ROG Thor, Seasonic, NZXT, UPS APC/CyberPower/Eaton | **Rất cao (±2–5%)** vì đo trực tiếp dòng/áp từng rail + AC đầu vào | DC rails (`12V/5V/3.3V`), AC Input (nếu PSU hỗ trợ), Hiệu suất thực, Nhiệt/Quạt PSU; UPS: Load %, VA/W, Battery | 10–50 ms (HID interrupt/feature report) | Rất thấp | **Không cần Admin** (với HID user-mode Read/Write chuẩn) | **Có** | Giao tiếp qua `HidD_*` / `CreateFile` chuẩn Windows HID API, không cần driver kernel tùy biến | **USB HID Class Spec / MIT code** (không dùng thư viện GPL) | **CHỌN (Hardware Measurement Tier):** Hỗ trợ chuẩn USB HID Power Device (Usage Page `0x84`/`0x85`) và adapter giao thức mở |
| **Ổ cắm thông minh (MQTT / Home Assistant / Shelly / Tapo / ESPHome)** | Mọi PC có LAN/Wi-Fi | **Cao nhất ở đầu AC tường (±1–3%)** sau hiệu chỉnh; lưu ý phân biệt `W` (Active) và `VA` (Apparent) | Toàn dàn (`WholeSetupAc`) hoặc riêng thùng máy (`PcAcOnly`), có kWh counter phần cứng | 50–1000 ms (bất đồng bộ qua HTTP/MQTT) | Rất thấp (< 0.1% CPU) | **Không cần Admin** | **Có** | Bắt buộc xác thực TLS/credential bằng Windows Credential Manager / DPAPI; tách biệt không cộng trùng lên P_PC_AC nội bộ | **MQTTnet 4.3.7.1207 (MIT)** + `HttpClient` chuẩn | **CHỌN (External Measured Tier):** Chuẩn vàng để đo AC tường và hiệu chỉnh (Hybrid Calibration) đường cong PSU |
| **JoularCore & dự án mã nguồn mở liên quan** | Đa nền tảng (Java/C#/PowerGadget) | Tốt về phương pháp luận phân bổ năng lượng theo tiến trình & RAPL | CPU/Process energy attribution | N/A | N/A | RAPL trên Windows thường qua Intel Power Gadget cũ (đã ngừng hỗ trợ) hoặc driver | Tham khảo kiến trúc | Không copy code GPL; JoularCore là GPL-3.0 | **GPL-3.0** (JoularCore) | **CHỈ THAM KHẢO HỌC THUẬT:** Tuyệt đối **không sao chép mã nguồn** GPL-3.0 của JoularCore; tự triển khai thuật toán phân bổ độc lập bằng MIT/C# dùng Windows `Energy Meter` + `Process` counters |

---

## 3. Phân tích Chi tiết Các Phát hiện Thực nghiệm Trên Máy Tham chiếu (2026-12-18)

Kiểm thử trực tiếp trên máy chủ phát triển (`Windows 11 Pro 10.0.26200`, `Admin = False`, `Intel Core i5-11400F`, `NVIDIA GeForce GTX 1050 Ti`):
1. **Windows Energy Meter (`\Energy Meter(*)`) hoạt động KHÔNG CẦN QUYỀN ADMIN:**
   - Phát hiện trực tiếp các instance: `RAPL_Package0_PKG`, `RAPL_Package0_PP0`, `RAPL_Package0_PP1`, `RAPL_Package0_DRAM`, `_Total`.
   - Cho phép đọc công suất CPU Package và DRAM với độ trễ < 2 ms ngay cả khi service chạy ở chế độ User-Mode không nâng quyền (`Admin: False`).
   - **Quy tắc chống cộng trùng rút ra:** `RAPL_Package0_PKG` bao trùm `PP0` (Cores) và `PP1` (Uncore/iGPU); do đó tuyệt đối không cộng `PP0`/`PP1` vào tổng `P_DC` khi `PKG` hợp lệ.
2. **NVIDIA GTX 1050 Ti và bẫy `NVML_ERROR_NOT_SUPPORTED`:**
   - `C:\Windows\System32\nvml.dll` tồn tại và trả về đầy đủ nhiệt độ (`40°C`), xung nhịp (`1759 MHz` / `3504 MHz`), Power Limit (`75.00 W`), nhưng `power.draw` trả `[N/A]` (`NVML_ERROR_NOT_SUPPORTED`) vì card 75W không có mạch shunt đo công suất trực tiếp.
   - **Quyết định kiến trúc:** Không bao giờ gán `0 W` và không bao giờ gán `75 W` (TDP/Power Limit). WattScope phân loại GPU này là `MeasurementType.Estimated`, dùng mô hình có giới hạn trên bởi `EnforcedPowerLimit` kết hợp `gpu_util` và `clock_ratio`, kèm biên độ sai số `±15–25%` hiển thị minh bạch cho người dùng.
3. **Chính sách Không Đánh Thức Linh Kiện (Zero Wake-Up Policy):**
   - Với hệ thống nhiều GPU (đặc biệt laptop Optimus/MUXless có dGPU ở trạng thái D3cold) và hệ thống có HDD cơ (`WDC WD800JD`, `ST3500312CS`), việc gọi trực tiếp NVML/ADLX hoặc ATA SMART `IDENTIFY` sẽ ép thiết bị thoát trạng thái ngủ, gây tốn điện thêm 10–30 W và giảm tuổi thọ ổ cứng.
   - **Giải pháp:** Kiểm tra `CM_Get_DevNode_Property` (`DEVPKEY_Device_PowerData`) cho GPU và `IOCTL_STORAGE_CHECK_POWER_MODE` / `PhysicalDisk` counters cho ổ cứng **trước** khi gọi API cảm biến sâu. Nếu thiết bị đang ngủ, xuất trạng thái `SensorStatus.Sleeping` (`PowerWatts = null`).
4. **Kiến trúc Không Đòi Tắt Bảo Mật:**
   - Không đóng gói driver kernel tự ký hay yêu cầu tắt Secure Boot / Memory Integrity (HVCI). Khi chạy Windows Service (`LocalSystem`), `LibreHardwareMonitorLib` cung cấp thêm cảm biến SuperIO/Fan/Motherboard; nếu môi trường bật HVCI chặt khiến driver kernel của LHM bị chặn, `HardwareMonitorProvider` bắt ngoại lệ an toàn và tự động chuyển sang chuỗi `WindowsEnergyMeterProvider` + `NvmlGpuProvider`/`AdlxGpuProvider` + `WmiAndPerfCounterEstimator`.

---

## 4. Kết luận & Kiến trúc Công nghệ Đề xuất

- **Stack tối ưu:** `.NET 8.0 LTS` + `C# 12` + `WPF` (UI mượt, RAM thấp < 150 MB, hỗ trợ Fluent/Liquid Glass, vượt trội hoàn toàn so với Electron vốn ngốn 250–500 MB RAM) + `Windows Service` + `Named Pipes` + `SQLite (WAL)`.
- **Độ sạch giấy phép (100% tương thích cả Open-Source lẫn Thương mại):** Toàn bộ dependency dùng `MIT` / `Apache-2.0` / `MPL-2.0` (`LibreHardwareMonitorLib 0.9.6` giữ nguyên bản không sửa đổi). Tuyệt đối không dùng EPPlus (commercial cap), QuestPDF (commercial cap), FluentAssertions v8+ (commercial license), HWiNFO SDK (proprietary), hoặc mã nguồn GPL-3.0 từ JoularCore.
