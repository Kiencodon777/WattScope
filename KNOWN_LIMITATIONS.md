# WattScope – PC Energy Monitor: Known Limitations (`KNOWN_LIMITATIONS.md`)

**Last Updated:** 2026-12-18 (v1.0.0 / Milestone M7)

---

## 1. Reference Hardware & OS Telemetry Limitations

1. **NVIDIA GeForce GTX 1050 Ti (and similar bus-powered 75 W GPUs) — `NVML_ERROR_NOT_SUPPORTED`:**
   - Verified live on this host (`nvml.dll` driver `32.0.15.8266`): `nvmlDeviceGetPowerUsage()` returns `NVML_ERROR_NOT_SUPPORTED` (`nvidia-smi` reports `[N/A]`) because the board lacks an onboard power shunt.
   - WattScope classifies this GPU as `MeasurementType.Estimated` (`±20%` error margin) derived from NVML utilization, core clock ratio, temperature, and `EnforcedPowerLimit (75.0 W)` — never `HardwareReported`, never `0 W`, and never raw TDP.
2. **Non-Admin / HVCI Mode (`Admin: False`) — LHM Ring0 MSR & SuperIO Sensors:**
   - Without Administrator / `LocalSystem` Service privileges (or when Windows Memory Integrity / HVCI blocks WinRing0), `LibreHardwareMonitorLib` cannot read CPU MSRs, VRM voltages, or motherboard SuperIO fan/temp sensors.
   - WattScope falls back cleanly: CPU Package power is measured via Windows `Energy Meter` (`RAPL_Package0_PKG`, non-Admin `HardwareReported`), while motherboard/RAM/storage/fans fall back to documented `Estimated` models and explicit `RequiresAdmin` capability entries.
3. **11th Gen Desktop F-Series (`i5-11400F`) RAPL Domains:**
   - `RAPL_Package0_PP1` (integrated GPU) and `RAPL_Package0_DRAM` report constant `0 mW / 0 pWh` on this F-series desktop CPU because iGPU is fused off and DRAM RAPL is unsupported. WattScope marks them `SensorStatus.Unsupported` rather than `0 W`.
4. **Motherboard, RAM, Storage & USB Peripherals without Dedicated Shunts:**
   - Desktop motherboards rarely expose direct VRM/RAM/PCIe/HDD wattmeters. Without an external whole-PC smart meter + Hybrid Calibration, `P_DC` includes documented estimation error (`±25%` RAM, `±30%` Motherboard/Storage, `±35%` USB HID) and a default generic `550 W 80 PLUS Bronze` PSU curve until user-configured or calibrated.
5. **Background Service Private Memory Footprint (`86.91 MB` avg vs `< 60 MB` reference target):**
   - While Background Service CPU (`0.455%` Run 1 / `0.573%` Run 2) meets or approaches the `< 0.50%` target, Private Memory measures `86.91 MB` due to WPF `HwndSource` (`UseWPF=true` in `WattScope.BackgroundService.csproj` for `SystemLifecycleMonitor`), `LibreHardwareMonitorLib`, SQLite, and `System.Management` WMI COM assemblies.

---

## 2. Features & Scenarios Marked `NOT VERIFIED`

Per strict verification honesty (`AGENTS.md §5`), the following items were **not** physically verifiable in this test environment and remain `NOT VERIFIED`:

| Area | Status | Reason |
|---|---|---|
| **Physical AC Wattmeter Accuracy (Kill-A-Watt / Fluke / Smart Plug vs `P_PC_AC` / `P_Total`)** | **NOT VERIFIED** | No external physical AC wattmeter is attached to this test PC; component & PSU efficiency models are verified analytically and via deterministic tests (`ACCURACY_REPORT.md`). |
| **Multi-Hour Soak Stability (1h / 8h / 24h continuous runs)** | **NOT VERIFIED** | Automated build/test/benchmark execution window is bounded to minutes; long-duration drift and memory stability were not executed. |
| **Live Physical S3 / Modern Standby Sleep & Wake Transitions** | **NOT VERIFIED** | Suspending the physical host would interrupt the execution environment; `OnPowerTransition(Suspend/Resume)` and startup crash-gap reconciliation are verified by automated unit/integration tests. |
| **Live Windows Service (`LocalSystem` Session 0) SCM Auto-Start & Reboot Persistence** | **NOT VERIFIED** | Current session runs unprivileged (`Admin: False`), preventing `sc.exe create` / reboot tests; ServiceMode ACLs and DPAPI `LocalMachine` secrets are verified via unit tests and `--user-mode` live runs. |
| **Live External EVN / MOIT / ChinhPhu Web Tariff Scraping** | **NOT VERIFIED** | Embedded schedule `EVN-2892-QD-BCT-2026-11-01` carries `VerifiedFromOfficialWeb = false` (`EmbeddedReferenceSeed`). `TariffHtmlParser` and `EvnTariffUpdater` are verified against deterministic mock HTML/HTTP fixtures; live government portal DOM changes require online verification. |
| **AMD ADLX (`amdadlx64.dll`), Intel Arc IGCL (`ControlLib.dll`), & Live MQTT/Shelly/Tapo/ESPHome/HID UPS Hardware** | **NOT VERIFIED** | Test workstation has Intel i5-11400F + NVIDIA GTX 1050 Ti with no AMD/Intel Arc GPU or physical smart meter/UPS hardware connected. |

---

## 3. Distribution & Installer Notes
- Release binaries target `.NET 8.0 LTS` (`net8.0-windows`, `win-x64`) framework-dependent (`--no-self-contained`), requiring **Microsoft .NET 8 Desktop Runtime (x64)** on target machines.
- `WattScope.iss` is provided as an Inno Setup 6 template; `scripts/package.ps1` generates the standalone native `WattScopeSetup.exe` directly without requiring Inno Setup (`iscc`) to be installed.
