using System.Diagnostics;
using System.Management;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Hardware;

/// <summary>
/// Collects static hardware inventory via WMI/CIM (CPU, RAM DIMMs/DDR/MT/s, Motherboard form factor,
/// Storage drives via Win32_DiskDrive + MSFT_PhysicalDisk, PnP non-GPU PCIe & USB HID counts)
/// and pairs it with fast non-Admin performance counters (Processor Information, Memory, PhysicalDisk).
/// </summary>
public sealed class WmiInventoryProvider : IHardwareSensorProvider, IDisposable
{
    private const long HddSleepCheckIntervalMs = 5_000;

    private readonly object _sync = new();
    private InventorySnapshot _inventory = new();
    private PerformanceCounter? _cpuUtilCounter;
    private PerformanceCounter? _availMemMbCounter;
    private readonly Dictionary<int, PerformanceCounter> _diskBusyCounters = new();
    private readonly Dictionary<int, (StoragePowerMode Mode, long CheckedTickMs)> _hddSleepCache = new();
    private bool _initialized;

    public string Name => "WmiInventoryProvider";
    public int Priority => 60;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _inventory = QueryHardwareInventory();
            InitializeCounters();
            _initialized = true;
        }

        return Task.CompletedTask;
    }

    public Task HandleTopologyChangeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _inventory = QueryHardwareInventory();
            DisposeCounters();
            InitializeCounters();
        }

        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<SensorCapabilityEntry>> DiscoverCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        var samples = await PollAsync(cancellationToken).ConfigureAwait(false);
        var entries = new List<SensorCapabilityEntry>(samples.Count);

        foreach (var s in samples)
        {
            var availability = s.Status switch
            {
                SensorStatus.Ok => s.MeasurementType == MeasurementType.Estimated
                    ? SensorAvailability.EstimatedOnly
                    : SensorAvailability.Available,
                SensorStatus.Sleeping => SensorAvailability.Sleeping,
                SensorStatus.Unsupported => SensorAvailability.Unsupported,
                _ => SensorAvailability.Error
            };

            entries.Add(new SensorCapabilityEntry(
                Name,
                s.DeviceId,
                s.SensorName,
                s.Category,
                s.MeasurementScope,
                availability,
                s.DiagnosticDetail ?? "WMI inventory + OS performance counter model"));
        }

        return entries;
    }

    public Task<IReadOnlyList<TelemetrySample>> PollAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        var ticks = Stopwatch.GetTimestamp();
        var samples = new List<TelemetrySample>();

        InventorySnapshot inv;
        double cpuUtilPct = 0.0;
        double memUtilPct = 0.25;
        var diskBusyByIndex = new Dictionary<int, double>();

        lock (_sync)
        {
            if (!_initialized)
            {
                _inventory = QueryHardwareInventory();
                InitializeCounters();
                _initialized = true;
            }

            inv = _inventory;
            cpuUtilPct = ReadCounterSafe(_cpuUtilCounter, 0.0, 100.0);

            if (inv.TotalMemoryMb > 0 && _availMemMbCounter is not null)
            {
                double availMb = ReadCounterSafe(_availMemMbCounter, 0.0, inv.TotalMemoryMb);
                memUtilPct = Math.Clamp((inv.TotalMemoryMb - availMb) / inv.TotalMemoryMb, 0.05, 1.0);
            }

            foreach (var kvp in _diskBusyCounters)
            {
                diskBusyByIndex[kvp.Key] = ReadCounterSafe(kvp.Value, 0.0, 100.0);
            }
        }

        // 1. RAM Estimation Sample
        if (inv.DimmCount > 0)
        {
            var (pBase, pDyn) = inv.DdrGeneration switch
            {
                3 => (1.5, 2.5),
                5 => (1.2, 2.8),
                _ => (1.0, 2.2) // DDR4 default
            };
            double speedFactor = inv.MemorySpeedMts > 0 ? Math.Clamp(inv.MemorySpeedMts / 3200.0, 0.75, 1.5) : 1.0;
            double ramWatts = inv.DimmCount * (pBase + pDyn * speedFactor * memUtilPct);

            samples.Add(new TelemetrySample
            {
                DeviceId = "inventory:ram",
                ComponentId = "inventory:ram",
                SensorId = "inventory:ram:estimated_power",
                SensorName = $"{inv.DimmCount}x DDR{inv.DdrGeneration} ({inv.TotalMemoryGb:F0} GB @ {inv.MemorySpeedMts} MT/s)",
                Provider = Name,
                Category = ComponentCategory.Ram,
                TimestampUtc = now,
                MonotonicTicks = ticks,
                PowerWatts = Math.Round(ramWatts, 2),
                MeasurementScope = MeasurementScope.Component,
                MeasurementType = MeasurementType.Estimated,
                Confidence = ConfidenceInfo.Medium(25.0, $"RAM model: {inv.DimmCount} DIMMs DDR{inv.DdrGeneration} ({pBase:F1}W idle + {pDyn:F1}W*speed*util)"),
                SampleAge = TimeSpan.Zero,
                Status = SensorStatus.Ok,
                DiagnosticDetail = $"WMI Win32_PhysicalMemory ({inv.DimmCount} DIMMs, {inv.TotalMemoryGb:F1} GB, DDR{inv.DdrGeneration}-{inv.MemorySpeedMts})",
                ExtraMetrics = new Dictionary<string, double>
                {
                    ["dimm_count"] = inv.DimmCount,
                    ["ddr_gen"] = inv.DdrGeneration,
                    ["ddr_generation"] = inv.DdrGeneration,
                    ["speed_mts"] = inv.MemorySpeedMts,
                    ["memory_speed_mts"] = inv.MemorySpeedMts,
                    ["memory_gb"] = inv.TotalMemoryGb,
                    ["mem_util"] = Math.Round(memUtilPct, 4),
                    ["memory_utilization_pct"] = Math.Round(memUtilPct * 100.0, 1),
                    ["cpu_utilization_pct"] = Math.Round(cpuUtilPct, 1)
                }
            });
        }

        // 2. Motherboard / Chipset / Non-GPU PCIe Estimation Metadata (full k_vrm*(P_cpu+P_ram) computed by PowerBreakdownEstimator)
        double chipsetIdle = inv.IsMobileFormFactor ? 4.0 : 12.0;

        samples.Add(new TelemetrySample
        {
            DeviceId = "inventory:motherboard",
            ComponentId = "inventory:motherboard",
            SensorId = "inventory:motherboard:estimated_power",
            SensorName = string.IsNullOrWhiteSpace(inv.MotherboardName) ? "Motherboard / Chipset" : inv.MotherboardName,
            Provider = Name,
            Category = ComponentCategory.Motherboard,
            TimestampUtc = now,
            MonotonicTicks = ticks,
            PowerWatts = null,
            MeasurementScope = MeasurementScope.Component,
            MeasurementType = MeasurementType.Estimated,
            Confidence = ConfidenceInfo.Low(30.0, $"Chipset baseline ({chipsetIdle:F0}W) + {inv.NonGpuPcieCount} non-GPU PCIe slots (2W/slot) + k_vrm*(P_cpu+P_ram)"),
            SampleAge = TimeSpan.Zero,
            Status = SensorStatus.Ok,
            DiagnosticDetail = $"Win32_BaseBoard '{inv.MotherboardName}', FormFactor={(inv.IsMobileFormFactor ? "Mobile" : "Desktop")}, NonGpuPCIe={inv.NonGpuPcieCount}",
            ExtraMetrics = new Dictionary<string, double>
            {
                ["is_mobile"] = inv.IsMobileFormFactor ? 1.0 : 0.0,
                ["chipset_idle_watts"] = chipsetIdle,
                ["active_pcie_non_gpu"] = inv.NonGpuPcieCount,
                ["pcie_non_gpu_count"] = inv.NonGpuPcieCount,
                ["cpu_utilization_pct"] = Math.Round(cpuUtilPct, 1),
                ["cpu_logical_cores"] = inv.LogicalCores
            }
        });

        // 3. Storage Drives (with passive IOCTL_STORAGE_CHECK_POWER_MODE standby guard)
        foreach (var disk in inv.Disks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double busyPct = diskBusyByIndex.TryGetValue(disk.Index, out double b) ? Math.Clamp(b, 0.0, 100.0) : 0.0;
            double activeRatio = busyPct / 100.0;

            bool isSleeping = false;
            if (disk.Category == ComponentCategory.StorageHdd)
            {
                if (busyPct > 0.1)
                {
                    isSleeping = false;
                    _hddSleepCache[disk.Index] = (StoragePowerMode.ActiveOrIdle, Environment.TickCount64);
                }
                else
                {
                    long tickMs = Environment.TickCount64;
                    if (_hddSleepCache.TryGetValue(disk.Index, out var cached) &&
                        (tickMs - cached.CheckedTickMs) < HddSleepCheckIntervalMs)
                    {
                        isSleeping = cached.Mode == StoragePowerMode.StandbySleeping;
                    }
                    else
                    {
                        var mode = PassivePowerStateProbe.CheckStoragePowerMode(disk.Index, busyPct);
                        _hddSleepCache[disk.Index] = (mode, tickMs);
                        isSleeping = mode == StoragePowerMode.StandbySleeping;
                    }
                }
            }

            if (isSleeping)
            {
                samples.Add(new TelemetrySample
                {
                    DeviceId = $"inventory:disk:{disk.Index}",
                    ComponentId = disk.Model,
                    SensorId = $"inventory:disk:{disk.Index}:power",
                    SensorName = disk.Model,
                    Provider = Name,
                    Category = disk.Category,
                    TimestampUtc = now,
                    MonotonicTicks = ticks,
                    PowerWatts = null,
                    MeasurementScope = MeasurementScope.Component,
                    MeasurementType = MeasurementType.Unavailable,
                    Confidence = ConfidenceInfo.None("Drive is in standby/sleep (0.3 W standby modeled by PowerEstimator)"),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.Sleeping,
                    DiagnosticDetail = $"PhysicalDrive{disk.Index} ({disk.Model}) reported Standby via IOCTL_STORAGE_CHECK_POWER_MODE; no SMART poll issued",
                    ExtraMetrics = new Dictionary<string, double>
                    {
                        ["disk_index"] = disk.Index,
                        ["active_ratio"] = 0.0,
                        ["disk_active_ratio"] = 0.0,
                        ["form_factor"] = disk.Is25InchFormFactor ? 2.5 : 3.5,
                        ["is_hdd_sleeping"] = 1.0,
                        ["standby_watts"] = 0.3
                    }
                });
                continue;
            }

            double diskWatts = disk.Category switch
            {
                ComponentCategory.StorageNvme => Math.Min(6.5, 0.8 + 3.5 * activeRatio),
                ComponentCategory.StorageSataSsd => 0.5 + 2.0 * activeRatio,
                ComponentCategory.StorageExternal => 1.0 + 2.0 * activeRatio,
                _ => disk.Is25InchFormFactor ? (1.2 + 1.5 * activeRatio) : (4.5 + 3.0 * activeRatio)
            };

            samples.Add(new TelemetrySample
            {
                DeviceId = $"inventory:disk:{disk.Index}",
                ComponentId = disk.Model,
                SensorId = $"inventory:disk:{disk.Index}:power",
                SensorName = disk.Model,
                Provider = Name,
                Category = disk.Category,
                TimestampUtc = now,
                MonotonicTicks = ticks,
                PowerWatts = Math.Round(diskWatts, 2),
                MeasurementScope = MeasurementScope.Component,
                MeasurementType = MeasurementType.Estimated,
                Confidence = ConfidenceInfo.Low(30.0, $"Storage activity model ({disk.Category}) using PhysicalDisk % Disk Time"),
                SampleAge = TimeSpan.Zero,
                Status = SensorStatus.Ok,
                DiagnosticDetail = $"PhysicalDrive{disk.Index} ({disk.Model}), Category={disk.Category}, Busy={busyPct:F1}%",
                ExtraMetrics = new Dictionary<string, double>
                {
                    ["disk_index"] = disk.Index,
                    ["active_ratio"] = activeRatio,
                    ["disk_active_ratio"] = activeRatio,
                    ["form_factor"] = disk.Is25InchFormFactor ? 2.5 : 3.5,
                    ["is_hdd_sleeping"] = 0.0
                }
            });
        }

        // 4. PSU-powered Internal / USB HID Peripherals
        if (inv.UsbHidCount > 0)
        {
            double hidBase = 1.0; // Base keyboard/mouse
            int extraUsb = Math.Max(0, inv.UsbHidCount - 2);
            double periphWatts = hidBase + extraUsb * 0.75;

            samples.Add(new TelemetrySample
            {
                DeviceId = "inventory:peripherals:usb",
                ComponentId = "inventory:peripherals:usb",
                SensorId = "inventory:peripherals:usb:estimated_power",
                SensorName = $"PSU-Powered USB/HID Peripherals ({inv.UsbHidCount} devices)",
                Provider = Name,
                Category = ComponentCategory.PeripheralInternal,
                TimestampUtc = now,
                MonotonicTicks = ticks,
                PowerWatts = Math.Round(periphWatts, 2),
                MeasurementScope = MeasurementScope.Component,
                MeasurementType = MeasurementType.Estimated,
                Confidence = ConfidenceInfo.Low(35.0, $"Base HID (1.0W) + {extraUsb} additional USB HID/hub endpoints (0.75W avg)"),
                SampleAge = TimeSpan.Zero,
                Status = SensorStatus.Ok,
                DiagnosticDetail = $"Enumerated {inv.UsbHidCount} active USB/HID PnP endpoints",
                ExtraMetrics = new Dictionary<string, double>
                {
                    ["usb_hid_count"] = inv.UsbHidCount
                }
            });
        }

        return Task.FromResult<IReadOnlyList<TelemetrySample>>(samples);
    }

    private void InitializeCounters()
    {
        try
        {
            if (PerformanceCounterCategory.Exists("Processor Information"))
            {
                _cpuUtilCounter = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total", readOnly: true);
                _ = _cpuUtilCounter.NextValue();
            }
        }
        catch
        {
            _cpuUtilCounter?.Dispose();
            _cpuUtilCounter = null;
        }

        try
        {
            if (PerformanceCounterCategory.Exists("Memory"))
            {
                _availMemMbCounter = new PerformanceCounter("Memory", "Available MBytes", readOnly: true);
                _ = _availMemMbCounter.NextValue();
            }
        }
        catch
        {
            _availMemMbCounter?.Dispose();
            _availMemMbCounter = null;
        }

        try
        {
            if (PerformanceCounterCategory.Exists("PhysicalDisk"))
            {
                var cat = new PerformanceCounterCategory("PhysicalDisk");
                foreach (string inst in cat.GetInstanceNames())
                {
                    if (string.Equals(inst, "_Total", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    int spaceIdx = inst.IndexOf(' ');
                    string numPart = spaceIdx > 0 ? inst[..spaceIdx] : inst;
                    if (int.TryParse(numPart, out int diskIdx) && !_diskBusyCounters.ContainsKey(diskIdx))
                    {
                        var pc = new PerformanceCounter("PhysicalDisk", "% Disk Time", inst, readOnly: true);
                        _ = pc.NextValue();
                        _diskBusyCounters[diskIdx] = pc;
                    }
                }
            }
        }
        catch
        {
            // Ignore PhysicalDisk counter init errors
        }
    }

    private static double ReadCounterSafe(PerformanceCounter? counter, double min, double max)
    {
        if (counter is null)
        {
            return min;
        }

        try
        {
            float v = counter.NextValue();
            if (float.IsNaN(v) || float.IsInfinity(v))
            {
                return min;
            }
            return Math.Clamp(v, min, max);
        }
        catch
        {
            return min;
        }
    }

    private static InventorySnapshot QueryHardwareInventory()
    {
        var snap = new InventorySnapshot();

        // CPU
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, NumberOfLogicalProcessors FROM Win32_Processor");
            using var col = searcher.Get();
            foreach (ManagementBaseObject obj in col)
            {
                using (obj)
                {
                    snap.CpuName = obj["Name"]?.ToString()?.Trim() ?? string.Empty;
                    snap.LogicalCores += Convert.ToInt32(obj["NumberOfLogicalProcessors"] ?? 0);
                }
            }
        }
        catch { }

        // RAM
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Capacity, Speed, ConfiguredClockSpeed, SMBIOSMemoryType FROM Win32_PhysicalMemory");
            long totalBytes = 0;
            int count = 0;
            int maxSpeed = 0;
            int ddrGen = 4;

            using var col = searcher.Get();
            foreach (ManagementBaseObject obj in col)
            {
                using (obj)
                {
                    count++;
                    if (obj["Capacity"] is not null)
                    {
                        totalBytes += Convert.ToInt64(obj["Capacity"]);
                    }

                    int speed = Convert.ToInt32(obj["ConfiguredClockSpeed"] ?? obj["Speed"] ?? 0);
                    if (speed > maxSpeed)
                    {
                        maxSpeed = speed;
                    }

                    int smbiosType = Convert.ToInt32(obj["SMBIOSMemoryType"] ?? 0);
                    ddrGen = smbiosType switch
                    {
                        24 => 3,
                        26 => 4,
                        34 or 35 => 5,
                        _ => maxSpeed >= 4400 ? 5 : (maxSpeed <= 2133 && maxSpeed > 0 ? 3 : 4)
                    };
                }
            }

            snap.DimmCount = count;
            snap.TotalMemoryGb = totalBytes / (1024.0 * 1024.0 * 1024.0);
            snap.TotalMemoryMb = totalBytes / (1024.0 * 1024.0);
            snap.MemorySpeedMts = maxSpeed;
            snap.DdrGeneration = ddrGen;
        }
        catch { }

        // Motherboard & Form Factor
        try
        {
            using var bb = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard");
            using var bbCol = bb.Get();
            foreach (ManagementBaseObject obj in bbCol)
            {
                using (obj)
                {
                    string mfg = obj["Manufacturer"]?.ToString()?.Trim() ?? "";
                    string prod = obj["Product"]?.ToString()?.Trim() ?? "";
                    snap.MotherboardName = $"{mfg} {prod}".Trim();
                    break;
                }
            }

            using var cs = new ManagementObjectSearcher("SELECT PCSystemType FROM Win32_ComputerSystem");
            using var csCol = cs.Get();
            foreach (ManagementBaseObject obj in csCol)
            {
                using (obj)
                {
                    int sysType = Convert.ToInt32(obj["PCSystemType"] ?? 1);
                    snap.IsMobileFormFactor = sysType == 2; // 2 = Mobile/Laptop
                    break;
                }
            }
        }
        catch { }

        // Storage: correlate MSFT_PhysicalDisk (MediaType/BusType) with Win32_DiskDrive
        var msftDisks = new Dictionary<int, (int MediaType, int BusType)>();
        try
        {
            using var msft = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DeviceId, MediaType, BusType FROM MSFT_PhysicalDisk");
            using var msftCol = msft.Get();
            foreach (ManagementBaseObject obj in msftCol)
            {
                using (obj)
                {
                    if (int.TryParse(obj["DeviceId"]?.ToString(), out int devId))
                    {
                        int mediaType = Convert.ToInt32(obj["MediaType"] ?? 0);
                        int busType = Convert.ToInt32(obj["BusType"] ?? 0);
                        msftDisks[devId] = (mediaType, busType);
                    }
                }
            }
        }
        catch { }

        try
        {
            using var drives = new ManagementObjectSearcher("SELECT Index, Model, InterfaceType, Size FROM Win32_DiskDrive");
            using var drivesCol = drives.Get();
            foreach (ManagementBaseObject obj in drivesCol)
            {
                using (obj)
                {
                    int idx = Convert.ToInt32(obj["Index"] ?? -1);
                    if (idx < 0)
                    {
                        continue;
                    }

                    string model = obj["Model"]?.ToString()?.Trim() ?? $"Disk {idx}";
                    string iface = obj["InterfaceType"]?.ToString() ?? string.Empty;
                    msftDisks.TryGetValue(idx, out var msftInfo);

                    ComponentCategory cat = ClassifyDiskCategory(model, iface, msftInfo.MediaType, msftInfo.BusType);
                    long sizeBytes = obj["Size"] is not null ? Convert.ToInt64(obj["Size"]) : 0;
                    bool is25 = cat == ComponentCategory.StorageHdd && sizeBytes > 0 && model.Contains("2.5", StringComparison.OrdinalIgnoreCase);

                    snap.Disks.Add(new DiskInventoryItem(idx, model, cat, is25));
                }
            }
        }
        catch { }

        // Non-GPU PCIe & unique physical USB HID devices (deduplicated by VID_xxxx&PID_xxxx)
        try
        {
            using var pnp = new ManagementObjectSearcher("SELECT PNPClass, DeviceID FROM Win32_PnPEntity WHERE Status='OK'");
            int pcieNonGpu = 0;
            var uniqueHidVidPid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int fallbackHid = 0;
            using var pnpCol = pnp.Get();
            foreach (ManagementBaseObject obj in pnpCol)
            {
                using (obj)
                {
                    string devId = obj["DeviceID"]?.ToString() ?? string.Empty;
                    string pnpClass = obj["PNPClass"]?.ToString() ?? string.Empty;

                    if (devId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.Equals(pnpClass, "Display", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(pnpClass, "System", StringComparison.OrdinalIgnoreCase))
                        {
                            pcieNonGpu++;
                        }
                    }
                    else if (devId.StartsWith("HID\\", StringComparison.OrdinalIgnoreCase))
                    {
                        int vidIdx = devId.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
                        if (vidIdx >= 0)
                        {
                            int endIdx = devId.IndexOf('\\', vidIdx);
                            int ampIdx = devId.IndexOf('&', vidIdx + 13);
                            int cut = endIdx > 0 && ampIdx > 0 ? Math.Min(endIdx, ampIdx) : (endIdx > 0 ? endIdx : (ampIdx > 0 ? ampIdx : devId.Length));
                            uniqueHidVidPid.Add(devId[vidIdx..cut]);
                        }
                        else
                        {
                            fallbackHid++;
                        }
                    }
                }
            }

            snap.NonGpuPcieCount = Math.Min(pcieNonGpu, 16);
            snap.UsbHidCount = Math.Min(uniqueHidVidPid.Count > 0 ? uniqueHidVidPid.Count : fallbackHid, 16);
        }
        catch { }

        return snap;
    }

    private static ComponentCategory ClassifyDiskCategory(string model, string iface, int msftMediaType, int msftBusType)
    {
        if (msftBusType == 7 || string.Equals(iface, "USB", StringComparison.OrdinalIgnoreCase))
        {
            return ComponentCategory.StorageExternal;
        }
        if (msftBusType == 17 || model.Contains("NVMe", StringComparison.OrdinalIgnoreCase))
        {
            return ComponentCategory.StorageNvme;
        }
        if (msftMediaType == 4 ||
            model.Contains("SSD", StringComparison.OrdinalIgnoreCase) ||
            model.Contains("T253", StringComparison.OrdinalIgnoreCase))
        {
            return ComponentCategory.StorageSataSsd;
        }
        if (msftMediaType == 3)
        {
            return ComponentCategory.StorageHdd;
        }

        return ComponentCategory.StorageHdd;
    }

    private void DisposeCounters()
    {
        _cpuUtilCounter?.Dispose();
        _cpuUtilCounter = null;
        _availMemMbCounter?.Dispose();
        _availMemMbCounter = null;
        foreach (var pc in _diskBusyCounters.Values)
        {
            pc.Dispose();
        }
        _diskBusyCounters.Clear();
        _hddSleepCache.Clear();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            DisposeCounters();
        }
    }

    private sealed class InventorySnapshot
    {
        public string CpuName { get; set; } = string.Empty;
        public int LogicalCores { get; set; }
        public int DimmCount { get; set; }
        public double TotalMemoryGb { get; set; }
        public double TotalMemoryMb { get; set; }
        public int MemorySpeedMts { get; set; }
        public int DdrGeneration { get; set; } = 4;
        public string MotherboardName { get; set; } = string.Empty;
        public bool IsMobileFormFactor { get; set; }
        public int NonGpuPcieCount { get; set; }
        public int UsbHidCount { get; set; }
        public List<DiskInventoryItem> Disks { get; } = [];
    }

    private sealed record DiskInventoryItem(
        int Index,
        string Model,
        ComponentCategory Category,
        bool Is25InchFormFactor);
}
