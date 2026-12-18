# WattScope – PC Energy Monitor: Dependencies & Licenses (`DEPENDENCIES_AND_LICENSES.md`)

**Audit Date:** 2026-12-18 (Milestone M7 Finalized)  
**Target Runtime:** `.NET 8.0 LTS` (`net8.0` / `net8.0-windows`, `win-x64`)  
**Vulnerability Audit Command:** `dotnet list "c:\Users\anhan\Downloads\New folder\WattScope\WattScope.sln" package --vulnerable --include-transitive`  
**Vulnerability Scan Result:** **0 Known Vulnerable Packages** across all 16 projects (`PASS`).

---

## 1. Direct NuGet Dependencies

| Package | Version | License | Modules | Distribution & Commercial Compliance |
|---|---|---|---|---|
| `LibreHardwareMonitorLib` | `0.9.6` | `MPL-2.0` (unmodified) | `WattScope.Hardware` | Compliant OSS & commercial distribution when unmodified. |
| `System.Management` | `10.0.2` | `MIT` | `WattScope.Hardware` | Fully permissive. |
| `System.Diagnostics.PerformanceCounter` | `8.0.1` | `MIT` | `WattScope.Hardware` | Fully permissive. |
| `Microsoft.Data.Sqlite` | `8.0.11` | `MIT` | `WattScope.Database` | Fully permissive. |
| `SQLitePCLRaw.lib.e_sqlite3` *(explicit security pin)* | `2.1.14` | `Apache-2.0` | `WattScope.Database` | Patched against `GHSA-2m69-gcr7-jv3q`; fully permissive. |
| `Microsoft.Extensions.Hosting.WindowsServices` | `8.0.1` | `MIT` | `WattScope.BackgroundService` | Fully permissive. |
| `Microsoft.Extensions.DependencyInjection` | `8.0.1` | `MIT` | `WattScope.BackgroundService`, `WattScope.UI` | Fully permissive. |
| `CommunityToolkit.Mvvm` | `8.4.2` | `MIT` | `WattScope.UI` | Fully permissive. |
| `H.NotifyIcon.Wpf` | `2.4.1` | `MIT` | `WattScope.Notifications`, `WattScope.UI` | Fully permissive. |
| `MQTTnet` | `4.3.7.1207` | `MIT` | `WattScope.SmartMeter` | Pinned v4 LTS API; fully permissive. |
| `ClosedXML` | `0.105.1` | `MIT` | `WattScope.Analytics` | Fully permissive (replaces commercial EPPlus). |
| `PDFsharp` | `6.2.4` | `MIT` | `WattScope.Analytics` | Replaces `PdfSharpCore` + `ImageSharp 1.0.4` CVEs; fully permissive (replaces QuestPDF). |
| `System.Security.Cryptography.Pkcs` *(explicit security pin)* | `10.0.16` | `MIT` | `WattScope.Analytics` | Patched against `GHSA-846f-f764-76mx` / `GHSA-2fmv-rv2c-59x7`. |
| `Serilog` | `4.4.2` | `Apache-2.0` | `WattScope.BackgroundService`, `WattScope.UI` | Fully permissive. |
| `Serilog.Sinks.File` | `6.0.0` | `Apache-2.0` | `WattScope.BackgroundService`, `WattScope.UI` | Fully permissive. |
| `System.Security.Cryptography.ProtectedData` | `8.0.0` | `MIT` | `WattScope.SmartMeter`, `WattScope.Hardware` | Fully permissive. |
| `Microsoft.NET.Test.Sdk` | `17.11.1` | `MIT` | `WattScope.Tests` (dev/test only) | Test harness only. |
| `xunit` / `xunit.runner.visualstudio` | `2.9.2` / `2.8.2` | `Apache-2.0` | `WattScope.Tests` (dev/test only) | Test harness only. |

---

## 2. Transitive Dependency Inventory & Licenses (`dotnet list package --include-transitive`)

| Transitive Package | Resolved Version | Parent Package(s) | License |
|---|---|---|---|
| `BlackSharp.Core` | `1.0.7` | `LibreHardwareMonitorLib` | `MPL-2.0` |
| `DiskInfoToolkit` | `1.1.2` | `LibreHardwareMonitorLib` | `MPL-2.0` |
| `RAMSPDToolkit-NDD` | `1.4.2` | `LibreHardwareMonitorLib` | `MPL-2.0` |
| `HidSharp` | `2.6.4` | `LibreHardwareMonitorLib` | `Apache-2.0` |
| `Mono.Posix.NETStandard` | `1.0.0` | `LibreHardwareMonitorLib` | `MIT` |
| `System.IO.Ports` (+ `runtime.*.System.IO.Ports`) | `10.0.3` | `LibreHardwareMonitorLib` | `MIT` |
| `System.CodeDom` | `10.0.2` | `System.Management` | `MIT` |
| `System.Configuration.ConfigurationManager` | `8.0.1` | `System.Diagnostics.PerformanceCounter` | `MIT` |
| `System.Diagnostics.EventLog` | `8.0.1` | `PerformanceCounter` / `Hosting` | `MIT` |
| `System.Threading.AccessControl` | `10.0.3` | `System.IO.Ports` | `MIT` |
| `Microsoft.Data.Sqlite.Core` | `8.0.11` | `Microsoft.Data.Sqlite` | `MIT` |
| `SQLitePCLRaw.bundle_e_sqlite3`, `.core`, `.provider.e_sqlite3` | `2.1.6` | `Microsoft.Data.Sqlite` | `Apache-2.0` |
| `ClosedXML.Parser` | `2.0.0` | `ClosedXML` | `MIT` |
| `DocumentFormat.OpenXml`, `.Framework` | `3.1.1` | `ClosedXML` | `MIT` |
| `ExcelNumberFormat` | `1.1.0` | `ClosedXML` | `MIT` |
| `RBush.Signed` | `4.0.0` | `ClosedXML` | `MIT` |
| `SixLabors.Fonts` | `1.0.0` | `ClosedXML` | `Apache-2.0` |
| `System.IO.Packaging` | `8.0.1` | `DocumentFormat.OpenXml` | `MIT` |
| `Microsoft.Bcl.Cryptography`, `System.Formats.Asn1` | `10.0.16` | `System.Security.Cryptography.Pkcs` | `MIT` |
| `H.NotifyIcon`, `H.GeneratedIcons.System.Drawing` | `2.4.1` | `H.NotifyIcon.Wpf` | `MIT` |
| `System.Drawing.Common` | `10.0.0` | `H.NotifyIcon.Wpf` | `MIT` |
| `Microsoft.Extensions.*` (`Configuration.*`, `Hosting.*`, `Logging.*`, `Diagnostics.*`, `Options.*`, `FileProviders.*`, `Primitives`) | `8.0.0–8.0.3` | `Hosting.WindowsServices`, `PDFsharp`, `DI` | `MIT` |
| `Microsoft.Win32.SystemEvents` | `10.0.0` | `System.Drawing.Common` | `MIT` |
| `System.ServiceProcess.ServiceController` | `8.0.1` | `Hosting.WindowsServices` | `MIT` |
| `System.Memory`, `System.Runtime.CompilerServices.Unsafe`, `System.ValueTuple` | `4.5.3–4.6.0` / `6.1.0` / `4.5.0` | Framework polyfills | `MIT` |
| `Microsoft.CodeCoverage`, `Microsoft.TestPlatform.*`, `Newtonsoft.Json` (`13.0.1`), `System.Reflection.Metadata` (`1.6.0`), `xunit.*` | `17.11.1` / `2.9.2` | `WattScope.Tests` only | `MIT` / `Apache-2.0` |

---

## 3. Excluded Packages & Policy Compliance
- **Zero GPL / AGPL / Commercial-Cap Dependencies:** `JoularCore` (GPL-3.0), `EPPlus` (Polyform), `QuestPDF` (revenue cap), `SixLabors.ImageSharp >= 3.x` (Split License), and `FluentAssertions >= 8` (commercial) are strictly excluded.
- **Zero Proprietary SDK Blobs:** No HWiNFO SDK, GPU-Z, or HWMonitor binaries are bundled; NVIDIA NVML, AMD ADLX/ADL, and Intel IGCL are probed dynamically from system drivers via `NativeLibrary.TryLoad`.
