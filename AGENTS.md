# AGENTS.md — WattScope Control & Engineering Invariants

This file defines mandatory project engineering rules, architectural boundaries, and verification honesty standards for **WattScope – PC Energy Monitor** (`c:\Users\anhan\Downloads\New folder\WattScope\`).

## 1. Repository & Workspace Isolation
- All project source files, tests, scripts, docs, and release artifacts MUST live strictly inside `c:\Users\anhan\Downloads\New folder\WattScope\`.
- NEVER modify, move, or delete pre-existing non-WattScope items in `c:\Users\anhan\Downloads\New folder\` (`phonebox`, `womic`, `AvBugReport.exe`, `avDump.exe`, `New folder.rar`, `VpnNM.exe`, `VpnSvc.exe`).
- Local Git repository ONLY (`git init` inside `WattScope/`). **NEVER** add a public remote and **NEVER** `git push` source code or release builds to any public repository.

## 2. Non-Negotiable Telemetry & Power Modeling Invariants
1. **Zero Fake Sensor Data in Production:** Never fabricate, randomize, or synthesize sensor power readings in production builds or runtime services. Deterministic `SimulatedSensorProvider` classes belong exclusively inside `tests/WattScope.Tests/` and must NEVER be registered in production DI containers.
2. **Never Equate TDP to Real Power:** Rated TDP / PL1 / Enforced Power Limit may only serve as an upper bound or calibration anchor inside documented estimation models, NEVER reported as measured real-time power.
3. **Never Default Broken Sensors to `0 W`:** Disconnected, timed-out, NaN, negative, or out-of-range (`> 10,000 W`) sensor readings MUST map to `PowerWatts = null` with explicit `SensorStatus` (`Unavailable`, `Stale`, `Disconnected`, `Faulted`) and gap/quality metadata — NEVER silently zeroed.
4. **Never Present Estimates as Hardware Measured:** Every reading carries explicit `MeasurementType` (`ExternalMeasured`, `HardwareReported`, `Estimated`, `UserConfigured`, `Unavailable`) and `ConfidenceInfo` (score, level, error margin %, assumptions).
5. **No Overlap Double-Counting:**
   - If CPU Package Power (`PKG`) is valid, exclude CPU Cores (`PP0`) and Uncore/iGPU (`PP1`) from `P_DC`. Include `DRAM` only when reported outside `PKG` or deduplicated explicitly.
   - If GPU Board Power (`TGP`) is valid, exclude GPU Core, GPU VRAM, and GPU Fans from `P_DC`.
   - Exclude GPU fans from system/AIO cooling estimates.
   - In `HardwareMeasurement` whole-system smart meter mode, NEVER add internal `P_PC_AC` onto external `P_Total`.
   - NEVER equate Smart Meter Apparent Power (`VA`) to Active Power (`W`); require `W`, or `VA * PF`, or explicitly tagged `Estimated` with assumed PF.
6. **Zero Wake-Up of Sleeping Components:**
   - Check device power state (`D3` / suspended via SetupAPI `CM_Get_DevNode_Property` and passive Windows `GPU Engine` counters) BEFORE querying NVML/ADLX on secondary dGPUs; emit `SensorStatus.Sleeping` without waking them.
   - Check storage standby state (`IOCTL_STORAGE_CHECK_POWER_MODE` / passive `PhysicalDisk` counters) BEFORE ATA `IDENTIFY`/SMART temperature queries; emit `SensorStatus.Sleeping` without spinning up standby HDDs.

## 3. Energy, Billing & Tariff Invariants
- **Energy Integration:** Use monotonic clock ticks (`Stopwatch.GetTimestamp() / Stopwatch.Frequency`) for active step duration and UTC timestamps for persistence/gaps. Never extrapolate pre-sleep power across Sleep/Hibernate/Shutdown/Crash gaps.
- **EVN Tariff Honesty:** Embedded `EVN-2892-QD-BCT-2026-11-01` seed (`1,901 / 2,289 / 2,894 / 3,456 / 3,844 đ/kWh` ex-VAT, `2,159.9037 đ/kWh` avg, `8%` VAT) MUST carry `SourceKind = EmbeddedReferenceSeed` and `VerifiedFromOfficialWeb = false` until `TariffUpdater` completes live HTTPS verification against official EVN/MOIT/ChinhPhu endpoints.
- **Fail-Closed Tariff Updates:** Reject malformed/unverified schedules, keep the last valid cached tariff, never mutate closed historical bills, and never execute downloaded code/scripts.
- **Decimal Precision & Reconciliation:** All VNĐ tier math uses `decimal`; `SUM(daily_cost_vnd)` in a billing cycle MUST equal `TotalCostIncVatVnd` with `0 VNĐ` drift via Largest Remainder allocation.

## 4. Security, Privileges & Privacy
- **Minimal Privileges:** Support both elevated Windows Service (`LocalSystem`) and unprivileged `--user-mode` background host seamlessly. Never require disabling Secure Boot, HVCI/Memory Integrity, or Windows Defender, and never ship untrusted/unsigned kernel drivers.
- **Named Pipe Security:** `WattScope.Telemetry.v1` enforces `PipeSecurity` allowing `LocalSystem`, `BuiltinAdministrators`, and `AuthenticatedUsers` while explicitly denying `NetworkSid` (`S-1-5-2`) with `MaxNumberOfServerInstances = 1`.
- **Privacy:** Application Energy Profiler uses process CPU/GPU/Disk/Memory metrics only — NEVER read window titles, keystrokes, clipboard, browser history, or file contents. Smart Energy Insights NEVER auto-modify BIOS, voltage, Power Plan, or kill processes without explicit user action & confirmation.

## 5. License Compliance & Verification Honesty
- **Allowed Licenses:** `MIT`, `Apache-2.0`, `BSD`, and unmodified `MPL-2.0` (`LibreHardwareMonitorLib`). No GPL/AGPL or commercial-cap packages.
- **Verification Honesty:** Any check that cannot be physically executed on the host (e.g., comparing against an external Kill-A-Watt/smart plug hardware meter, or 8h/24h soak tests exceeding the execution window) MUST be recorded as `NOT VERIFIED` with exact technical rationale — NEVER fabricated as `PASS`.
