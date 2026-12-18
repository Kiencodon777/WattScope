# WattScope – PC Energy Monitor: Security & Vulnerability Report (`SECURITY_REPORT.md`)

**Audit Date:** 2026-12-18  
**Milestone:** M7 Security & Dependency Verification  
**Scope:** NuGet dependency CVE scan, Named Pipe IPC ACLs, cross-session Smart Meter secret protection, TLS validation, HTML tariff parser safety, hardware driver privilege boundaries, and application telemetry privacy.

---

## 1. NuGet Vulnerability Scan (Before -> Remediated -> Clean)

### Initial M7 Scan Output (`dotnet list WattScope.sln package --vulnerable --include-transitive`)
The initial transitive audit detected two vulnerable transitive packages:
1. `SQLitePCLRaw.lib.e_sqlite3 2.1.6` (High, `GHSA-2m69-gcr7-jv3q` via `Microsoft.Data.Sqlite 8.0.11`).
2. `SixLabors.ImageSharp 1.0.4` (High/Moderate, 8 advisories via `PdfSharpCore 1.3.67`).

### Remediation Applied (Permissive Licenses Preserved)
1. Pinned `SQLitePCLRaw.lib.e_sqlite3` to **`2.1.14`** (`Apache-2.0`, patched beyond `<= 2.1.11` advisory range) in `src/WattScope.Database/WattScope.Database.csproj`.
2. Migrated PDF export from `PdfSharpCore 1.3.67` to **`PDFsharp 6.2.4`** (`MIT`) + pinned **`System.Security.Cryptography.Pkcs 10.0.16`** (`MIT`, clearing `8.0.1` advisories `GHSA-846f-f764-76mx` and `GHSA-2fmv-rv2c-59x7`) in `src/WattScope.Analytics/WattScope.Analytics.csproj`, eliminating `SixLabors.ImageSharp` entirely.

### Final Verified Scan Output (`0` Vulnerable Packages Across All 16 Projects)
```text
The following sources were used:
   https://api.nuget.org/v3/index.json

The given project `WattScope.Core` has no vulnerable packages given the current sources.
The given project `WattScope.Hardware` has no vulnerable packages given the current sources.
The given project `WattScope.Telemetry` has no vulnerable packages given the current sources.
The given project `WattScope.PowerEstimator` has no vulnerable packages given the current sources.
The given project `WattScope.EnergyEngine` has no vulnerable packages given the current sources.
The given project `WattScope.BillingEngine` has no vulnerable packages given the current sources.
The given project `WattScope.TariffUpdater` has no vulnerable packages given the current sources.
The given project `WattScope.Database` has no vulnerable packages given the current sources.
The given project `WattScope.SmartMeter` has no vulnerable packages given the current sources.
The given project `WattScope.Analytics` has no vulnerable packages given the current sources.
The given project `WattScope.Calibration` has no vulnerable packages given the current sources.
The given project `WattScope.Notifications` has no vulnerable packages given the current sources.
The given project `WattScope.BackgroundService` has no vulnerable packages given the current sources.
The given project `WattScope.UI` has no vulnerable packages given the current sources.
The given project `WattScope.Installer` has no vulnerable packages given the current sources.
The given project `WattScope.Tests` has no vulnerable packages given the current sources.
```

---

## 2. Named Pipe IPC Access Control (`WattScope.Telemetry.v1`)

Implemented in `src/WattScope.BackgroundService/NamedPipeIpcServer.cs`:
- **Pipe Name:** `WattScope.Telemetry.v1`
- **Instance Limit:** `MaxNumberOfServerInstances = 1` (`PipeConstants.MaxServerInstances = 1`), combined with `Global\WattScope.BackgroundHost.Mutex` to prevent pipe hijacking or race conditions.
- **Explicit `PipeSecurity` ACL (`CreateDefaultPipeSecurity`):**
  - `Allow ReadWrite`: `LocalSystemSid` (`S-1-5-18`)
  - `Allow ReadWrite`: `BuiltinAdministratorsSid` (`S-1-5-32-544`)
  - `Allow ReadWrite`: `AuthenticatedUserSid` (`S-1-5-11`) — allows unprivileged `WattScope.UI` (`Admin: False`) to talk to Session 0 `LocalSystem` service.
  - `Deny FullControl`: `NetworkSid` (`S-1-5-2`) — blocks all remote SMB/network pipe connections.
- **Framing & Memory DoS Guard:** Length-prefixed JSON framing capped at `MaxMessageBytes = 8 MiB`.
- **Automated Verification:** `BackgroundServiceAndIpcTests.PipeSecurityAcl_AllowsLocalSystemAdminsAuthenticatedUsersAndDeniesNetworkSid` (`PASS`).

---

## 3. Cross-Session Smart Meter Secret Storage (`CrossSessionSecretStore.cs`)

Implemented in `src/WattScope.SmartMeter/CrossSessionSecretStore.cs`:
- **User-Mode (`--user-mode` / Portable):**
  - Primary: Windows Credential Manager (`advapi32.dll` `CredWriteW`/`CredReadW`, `CRED_TYPE_GENERIC`, prefix `WattScope:SmartMeter:`).
  - Fallback: DPAPI `DataProtectionScope.CurrentUser` with domain entropy `WattScope.SmartMeter.Secrets.v1`.
- **Windows Service Mode (`LocalSystem` Session 0):**
  - UI submits secrets over the local authenticated Named Pipe (`IpcCommands.SaveSmartMeterSecret`).
  - Service encrypts secrets via `ProtectedData.Protect(..., entropy, DataProtectionScope.LocalMachine)` to `%ProgramData%\WattScope\secrets.dat` and applies a protected NTFS DACL (`SetAccessRuleProtection(true, false)`) granting `FullControl` exclusively to `SYSTEM` and `BuiltinAdministrators`.
- **Documented Trade-Off:** Because `LocalSystem` Session 0 cannot read interactive users' `CurrentUser` DPAPI/Credential Manager vaults, `DataProtectionScope.LocalMachine` is used in Service Mode, relying on NTFS ACL isolation (`SYSTEM` + `Administrators` only) to block non-Admin local accounts from reading `secrets.dat`.

---

## 4. Network, TLS & HTML Parser Safety

- **EVN Tariff Updater (`EvnTariffUpdater.cs`, `TariffHtmlParser.cs`):**
  - Enforces HTTPS-only (`Uri.UriSchemeHttps`) and an explicit domain allowlist (`evn.com.vn`, `cskh.evnspc.vn`, `moit.gov.vn`, `chinhphu.vn`, `baochinhphu.vn`).
  - Uses default `SocketsHttpHandler` TLS certificate chain validation (never sets `ServerCertificateCustomValidationCallback` to bypass invalid certs).
  - `TariffHtmlParser` strips `<script>` and `<style>` blocks, decodes entities via `WebUtility.HtmlDecode`, and applies compiled regexes + `TariffScheduleValidator` fail-closed bounds (`Tiers.Count >= 4`, monotonic boundaries starting at `0`, prices `[500..15000] đ/kWh`, `VatRate [0..0.20]`). **Never executes downloaded scripts or code.**
- **Smart Meter Clients (`MqttSmartMeterClient.cs`, `HttpSmartMeterClients.cs`, `TapoSmartMeterClient.cs`):**
  - TLS verification remains enabled by default when `UseTls = true` (MQTT `WithTlsOptions(tls => tls.UseTls())` and `HttpClient` system trust store).
  - Note: Local LAN smart plugs (Shelly Gen1/2, ESPHome, Tapo KLAP) commonly operate over local-network HTTP on user-configured LAN IPs; credentials are never logged in Serilog outputs.

---

## 5. Privilege Boundaries, Driver Safety & Privacy Invariants

- **No Untrusted Kernel Drivers / No HVCI/Secure Boot Bypass:**
  - `LibreHardwareMonitorLib 0.9.6` is used unmodified (`MPL-2.0`). WattScope **never** instructs users to disable Secure Boot, Memory Integrity (HVCI), or Windows Defender.
  - When running non-elevated (`Admin: False`) or when WinRing0 is blocked by HVCI, `LibreHardwareMonitorProvider` skips blocked CPU/SuperIO Ring0 probes cleanly and relies on Windows native `Energy Meter` (RAPL EMI), `NVML`, `DXGI`/`GPU Engine`, `DDC/CI`, and `WMI` — all working without Administrator rights.
- **Process Energy Profiler Privacy (`WindowsProcessMetricsSource`):**
  - Strictly reads `Process.ProcessName`, `Id`, `WorkingSet64`, `TotalProcessorTime`, and Win32 `GetProcessIoCounters`.
  - **Never** reads `MainWindowTitle`, keystrokes, clipboard, browser history, or file contents.
- **Non-Intrusive Insights (`SmartInsightsAdvisor`):**
  - Recommendations are read-only diagnostics; WattScope **never** alters CPU voltage, BIOS settings, Windows Power Plans, or terminates user processes automatically.
- **Archive Extraction Safety (`InstallEngine.cs`):**
  - Embedded payload extraction validates canonical destination paths against `targetDir` prefix to prevent Zip-Slip directory traversal.
