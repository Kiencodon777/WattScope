using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using LibreHardwareMonitor.Hardware;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Hardware;

/// <summary>
/// Wraps LibreHardwareMonitorLib 0.9.6 (unmodified MPL-2.0) with strict safety guards:
/// 1. Never crashes when non-Admin or when WinRing0 is blocked by HVCI/Memory Integrity.
/// 2. Never requires disabling Secure Boot, HVCI, or Defender.
/// 3. Performs passive D3 (GPU) and IOCTL_STORAGE_CHECK_POWER_MODE (HDD) checks before calling Update(),
///    ensuring sleeping secondary dGPUs and standby HDDs are never woken.
/// </summary>
public sealed class LibreHardwareMonitorProvider : IHardwareSensorProvider, IDisposable
{
    private const long LhmPollCacheTtlMs = 3_000;

    private readonly object _sync = new();
    private Computer? _computer;
    private bool _opened;
    private bool _isElevated;
    private string? _openError;
    private bool _ring0BlockedOrUnprivileged;
    private IReadOnlyList<GpuAdapterInfo> _gpuAdapters = Array.Empty<GpuAdapterInfo>();
    private readonly Dictionary<string, PerformanceCounter> _diskBusyCounters = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, double> _diskBusyByModel = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
    private List<TelemetrySample>? _cachedSamples;
    private long _cachedSamplesTickMs;
    private string? _lastTopologySignature;

    public string Name => "LibreHardwareMonitor";
    public int Priority => 70;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _isElevated = PassivePowerStateProbe.IsProcessElevated();
            _gpuAdapters = GpuEngineCounterReader.EnumerateAdapters();
            InitializeDiskCounters();
            OpenComputerSafely();
            _lastTopologySignature = ComputeTopologySignatureLocked();
            _cachedSamples = null;
            _cachedSamplesTickMs = 0;
        }

        return Task.CompletedTask;
    }

    public Task HandleTopologyChangeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _isElevated = PassivePowerStateProbe.IsProcessElevated();
            _gpuAdapters = GpuEngineCounterReader.EnumerateAdapters(forceRefresh: true);
            string newSignature = ComputeTopologySignatureLocked();

            // Skip expensive CloseComputerSafely/OpenComputerSafely (2.4-2.6s) unless GPU/Storage/PnP device count actually changed.
            if (_opened && string.Equals(newSignature, _lastTopologySignature, StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            DisposeDiskCounters();
            InitializeDiskCounters();
            CloseComputerSafely();
            OpenComputerSafely();
            _lastTopologySignature = ComputeTopologySignatureLocked();
            _cachedSamples = null;
            _cachedSamplesTickMs = 0;
        }

        return Task.CompletedTask;
    }

    private string ComputeTopologySignatureLocked()
    {
        int diskCount = 0;
        try
        {
            if (PerformanceCounterCategory.Exists("PhysicalDisk"))
            {
                var cat = new PerformanceCounterCategory("PhysicalDisk");
                diskCount = cat.GetInstanceNames().Count(n => !string.Equals(n, "_Total", StringComparison.OrdinalIgnoreCase));
            }
        }
        catch
        {
            diskCount = _diskBusyCounters.Count;
        }

        string gpuSig = string.Join(";", _gpuAdapters.Select(a => $"{a.VendorId:X4}:{a.DeviceId:X4}:{a.Luid:X16}"));
        return $"elev={_isElevated}|gpus={_gpuAdapters.Count}[{gpuSig}]|disks={diskCount}";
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
                SensorStatus.RequiresAdmin => SensorAvailability.RequiresAdmin,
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
                s.DiagnosticDetail ?? "LibreHardwareMonitor sensor"));
        }

        if (entries.Count == 0 && _ring0BlockedOrUnprivileged)
        {
            entries.Add(new SensorCapabilityEntry(
                Name,
                "lhm:ring0",
                "LibreHardwareMonitor Kernel/SuperIO",
                ComponentCategory.Motherboard,
                MeasurementScope.Component,
                SensorAvailability.RequiresAdmin,
                _openError ?? "Requires elevated Windows Service or HVCI-compatible sensor fallback"));
        }

        return entries;
    }

    public Task<IReadOnlyList<TelemetrySample>> PollAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        var ticks = Stopwatch.GetTimestamp();
        long nowMs = Environment.TickCount64;

        lock (_sync)
        {
            if (_cachedSamples is not null && (nowMs - _cachedSamplesTickMs) < LhmPollCacheTtlMs)
            {
                var reStamped = new List<TelemetrySample>(_cachedSamples.Count);
                foreach (var s in _cachedSamples)
                {
                    reStamped.Add(s with { TimestampUtc = now, MonotonicTicks = ticks });
                }
                return Task.FromResult<IReadOnlyList<TelemetrySample>>(reStamped);
            }
        }

        var samples = new List<TelemetrySample>();
        var gpuUtils = GpuEngineCounterReader.SampleUtilizationByLuid();

        lock (_sync)
        {
            _diskBusyByModel = SamplePhysicalDiskBusyMapLocked();
            if (!_opened)
            {
                OpenComputerSafely();
            }

            if (_computer is null || !_opened)
            {
                samples.Add(new TelemetrySample
                {
                    DeviceId = "lhm:host",
                    ComponentId = "lhm:host",
                    SensorId = "lhm:host:status",
                    SensorName = "LibreHardwareMonitor Host",
                    Provider = Name,
                    Category = ComponentCategory.Motherboard,
                    TimestampUtc = now,
                    MonotonicTicks = ticks,
                    PowerWatts = null,
                    MeasurementScope = MeasurementScope.Component,
                    MeasurementType = MeasurementType.Unavailable,
                    Confidence = ConfidenceInfo.None(_openError ?? "LHM failed to open"),
                    SampleAge = TimeSpan.Zero,
                    Status = _isElevated ? SensorStatus.Unsupported : SensorStatus.RequiresAdmin,
                    DiagnosticDetail = _openError ?? "LHM sensors unavailable without elevation or kernel driver blocked by HVCI"
                });
                return Task.FromResult<IReadOnlyList<TelemetrySample>>(samples);
            }

            bool sawAnyCpuPower = false;
            bool sawAnyMotherboardSensor = false;

            foreach (IHardware hw in _computer.Hardware)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    if (IsGpuHardware(hw.HardwareType) && IsLhmGpuSleeping(hw, gpuUtils))
                    {
                        samples.Add(new TelemetrySample
                        {
                            DeviceId = $"lhm:{hw.Identifier}",
                            ComponentId = $"lhm:{hw.Identifier}",
                            SensorId = $"lhm:{hw.Identifier}:sleep",
                            SensorName = $"{hw.Name} (Sleeping GPU)",
                            Provider = Name,
                            Category = ComponentCategory.GpuBoard,
                            TimestampUtc = now,
                            MonotonicTicks = ticks,
                            PowerWatts = null,
                            MeasurementScope = MeasurementScope.GpuBoard,
                            MeasurementType = MeasurementType.Unavailable,
                            Confidence = ConfidenceInfo.None("GPU is in D3 suspended state"),
                            SampleAge = TimeSpan.Zero,
                            Status = SensorStatus.Sleeping,
                            DiagnosticDetail = "Skipped LHM GPU Update() because passive D3 check reported suspended state"
                        });
                        continue;
                    }

                    if (hw.HardwareType == HardwareType.Storage && IsLhmStorageSleeping(hw, out int? driveIdx))
                    {
                        samples.Add(new TelemetrySample
                        {
                            DeviceId = $"lhm:{hw.Identifier}",
                            ComponentId = $"lhm:{hw.Identifier}",
                            SensorId = $"lhm:{hw.Identifier}:sleep",
                            SensorName = $"{hw.Name} (Standby Storage)",
                            Provider = Name,
                            Category = InferStorageCategory(hw.Name),
                            TimestampUtc = now,
                            MonotonicTicks = ticks,
                            PowerWatts = null,
                            MeasurementScope = MeasurementScope.Component,
                            MeasurementType = MeasurementType.Unavailable,
                            Confidence = ConfidenceInfo.None("Storage drive is in standby/sleep"),
                            SampleAge = TimeSpan.Zero,
                            Status = SensorStatus.Sleeping,
                            DiagnosticDetail = $"Skipped LHM Storage Update() on PhysicalDrive{driveIdx} because IOCTL_STORAGE_CHECK_POWER_MODE reported standby"
                        });
                        continue;
                    }

                    hw.Update();
                    foreach (IHardware sub in hw.SubHardware)
                    {
                        try
                        {
                            sub.Update();
                        }
                        catch
                        {
                            // Sub-hardware SuperIO/EC update failures are non-fatal
                        }
                    }

                    CollectHardwareSamples(hw, now, ticks, samples, ref sawAnyCpuPower, ref sawAnyMotherboardSensor);
                    foreach (IHardware sub in hw.SubHardware)
                    {
                        CollectHardwareSamples(sub, now, ticks, samples, ref sawAnyCpuPower, ref sawAnyMotherboardSensor);
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or Win32Exception or COMException or DllNotFoundException)
                {
                    _ring0BlockedOrUnprivileged = true;
                    samples.Add(new TelemetrySample
                    {
                        DeviceId = $"lhm:{hw.Identifier}",
                        ComponentId = $"lhm:{hw.Identifier}",
                        SensorId = $"lhm:{hw.Identifier}:access",
                        SensorName = hw.Name,
                        Provider = Name,
                        Category = MapDefaultHardwareCategory(hw.HardwareType, hw.Name),
                        TimestampUtc = now,
                        MonotonicTicks = ticks,
                        PowerWatts = null,
                        MeasurementScope = MeasurementScope.Component,
                        MeasurementType = MeasurementType.Unavailable,
                        Confidence = ConfidenceInfo.None(ex.Message),
                        SampleAge = TimeSpan.Zero,
                        Status = _isElevated ? SensorStatus.Unsupported : SensorStatus.RequiresAdmin,
                        DiagnosticDetail = $"LHM node '{hw.Name}' requires elevation or WinRing0 is blocked by HVCI: {ex.Message}"
                    });
                }
                catch (Exception ex)
                {
                    samples.Add(new TelemetrySample
                    {
                        DeviceId = $"lhm:{hw.Identifier}",
                        ComponentId = $"lhm:{hw.Identifier}",
                        SensorId = $"lhm:{hw.Identifier}:error",
                        SensorName = hw.Name,
                        Provider = Name,
                        Category = MapDefaultHardwareCategory(hw.HardwareType, hw.Name),
                        TimestampUtc = now,
                        MonotonicTicks = ticks,
                        PowerWatts = null,
                        MeasurementScope = MeasurementScope.Component,
                        MeasurementType = MeasurementType.Unavailable,
                        Confidence = ConfidenceInfo.None(ex.Message),
                        SampleAge = TimeSpan.Zero,
                        Status = SensorStatus.Faulted,
                        DiagnosticDetail = $"LHM update error on '{hw.Name}': {ex.Message}"
                    });
                }
            }

            if (!_isElevated && !sawAnyCpuPower)
            {
                _ring0BlockedOrUnprivileged = true;
                samples.Add(new TelemetrySample
                {
                    DeviceId = "lhm:cpu:msr",
                    ComponentId = "lhm:cpu:msr",
                    SensorId = "lhm:cpu:msr:requires_admin",
                    SensorName = "LHM CPU MSR / SuperIO",
                    Provider = Name,
                    Category = ComponentCategory.Motherboard,
                    TimestampUtc = now,
                    MonotonicTicks = ticks,
                    PowerWatts = null,
                    MeasurementScope = MeasurementScope.Component,
                    MeasurementType = MeasurementType.Unavailable,
                    Confidence = ConfidenceInfo.None("Non-elevated process cannot access WinRing0 MSR/SuperIO"),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.RequiresAdmin,
                    DiagnosticDetail = "Non-Admin mode: MSR/SuperIO sensors require Windows Service (LocalSystem); WindowsEnergyMeterProvider handles CPU RAPL without Admin"
                });
            }

            _cachedSamples = samples;
            _cachedSamplesTickMs = Environment.TickCount64;
        }

        return Task.FromResult<IReadOnlyList<TelemetrySample>>(samples);
    }

    private void CollectHardwareSamples(
        IHardware hw,
        DateTimeOffset now,
        long ticks,
        List<TelemetrySample> output,
        ref bool sawAnyCpuPower,
        ref bool sawAnyMotherboardSensor)
    {
        if (hw.Sensors is null || hw.Sensors.Length == 0)
        {
            return;
        }

        // Gather non-power telemetry (temps, fans, loads, voltages) into ExtraMetrics per hardware node
        var nodeMetrics = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (ISensor s in hw.Sensors)
        {
            if (!s.Value.HasValue || float.IsNaN(s.Value.Value) || float.IsInfinity(s.Value.Value))
            {
                continue;
            }

            if (s.SensorType == SensorType.Temperature)
            {
                string key = $"temp_{SanitizeKey(s.Name)}_c";
                nodeMetrics.TryAdd(key, s.Value.Value);
            }
            else if (s.SensorType == SensorType.Load)
            {
                string key = $"load_{SanitizeKey(s.Name)}_pct";
                nodeMetrics.TryAdd(key, s.Value.Value);
            }
            else if (s.SensorType == SensorType.Fan)
            {
                sawAnyMotherboardSensor = true;
                double rpm = s.Value.Value;
                if (hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                {
                    // GPU fans belong to GpuFan (excluded from CoolingFan to prevent double-counting!)
                    nodeMetrics[$"gpu_fan_{SanitizeKey(s.Name)}_rpm"] = rpm;
                }
                else
                {
                    bool isPump = s.Name.Contains("Pump", StringComparison.OrdinalIgnoreCase) ||
                                  s.Name.Contains("AIO", StringComparison.OrdinalIgnoreCase);
                    output.Add(new TelemetrySample
                    {
                        DeviceId = $"lhm:{hw.Identifier}",
                        ComponentId = $"lhm:{s.Identifier}",
                        SensorId = $"lhm:{s.Identifier}",
                        SensorName = $"{hw.Name} - {s.Name}",
                        Provider = Name,
                        Category = isPump ? ComponentCategory.CoolingPump : ComponentCategory.CoolingFan,
                        TimestampUtc = now,
                        MonotonicTicks = ticks,
                        PowerWatts = null,
                        MeasurementScope = MeasurementScope.Component,
                        MeasurementType = MeasurementType.Unavailable,
                        Confidence = ConfidenceInfo.Low(25.0, "Fan RPM reported; power estimated from RPM curve when model active"),
                        SampleAge = TimeSpan.Zero,
                        Status = SensorStatus.Ok,
                        DiagnosticDetail = $"Fan/Pump tachometer: {rpm:F0} RPM",
                        ExtraMetrics = new Dictionary<string, double>
                        {
                            ["rpm"] = rpm,
                            ["fan_rpm"] = rpm,
                            ["max_rpm"] = 2000.0,
                            ["rpm_ratio"] = Math.Clamp(rpm / 2000.0, 0.0, 1.0)
                        }
                    });
                }
            }
        }

        // Emit Power sensors
        foreach (ISensor s in hw.Sensors)
        {
            if (s.SensorType != SensorType.Power)
            {
                continue;
            }

            if (hw.HardwareType is HardwareType.Motherboard or HardwareType.SuperIO)
            {
                sawAnyMotherboardSensor = true;
            }

            var (cat, scope) = MapPowerSensor(hw.HardwareType, s.Name);
            if (!s.Value.HasValue || float.IsNaN(s.Value.Value) || float.IsInfinity(s.Value.Value))
            {
                output.Add(new TelemetrySample
                {
                    DeviceId = $"lhm:{hw.Identifier}",
                    ComponentId = $"lhm:{s.Identifier}",
                    SensorId = $"lhm:{s.Identifier}",
                    SensorName = $"{hw.Name} - {s.Name}",
                    Provider = Name,
                    Category = cat,
                    TimestampUtc = now,
                    MonotonicTicks = ticks,
                    PowerWatts = null,
                    MeasurementScope = scope,
                    MeasurementType = MeasurementType.Unavailable,
                    Confidence = ConfidenceInfo.None("LHM sensor returned null/NaN"),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.Unsupported,
                    DiagnosticDetail = "LHM sensor exposed but returned no valid reading"
                });
                continue;
            }

            double watts = s.Value.Value;
            // In non-Admin or HVCI-restricted environments, LHM CPU MSR / GPU sensors often report 0.0f.
            // Never report 0.0 W as valid HardwareReported power!
            if (watts <= 0.0)
            {
                if (hw.HardwareType == HardwareType.Cpu)
                {
                    output.Add(new TelemetrySample
                    {
                        DeviceId = $"lhm:{hw.Identifier}",
                        ComponentId = $"lhm:{s.Identifier}",
                        SensorId = $"lhm:{s.Identifier}",
                        SensorName = $"{hw.Name} - {s.Name}",
                        Provider = Name,
                        Category = cat,
                        TimestampUtc = now,
                        MonotonicTicks = ticks,
                        PowerWatts = null,
                        MeasurementScope = scope,
                        MeasurementType = MeasurementType.Unavailable,
                        Confidence = ConfidenceInfo.None("LHM CPU MSR returned <= 0 W (requires Admin/Service or unsupported domain)"),
                        SampleAge = TimeSpan.Zero,
                        Status = _isElevated ? SensorStatus.Unsupported : SensorStatus.RequiresAdmin,
                        DiagnosticDetail = $"LHM {hw.HardwareType}/{s.Name} returned {watts:F2} W (MSR/Ring0 inaccessible or domain inactive)"
                    });
                }
                continue;
            }

            if (hw.HardwareType == HardwareType.Cpu)
            {
                sawAnyCpuPower = true;
            }

            output.Add(new TelemetrySample
            {
                DeviceId = $"lhm:{hw.Identifier}",
                ComponentId = hw.Name,
                SensorId = $"lhm:{s.Identifier}",
                SensorName = $"{hw.Name} - {s.Name}",
                Provider = Name,
                Category = cat,
                TimestampUtc = now,
                MonotonicTicks = ticks,
                PowerWatts = Math.Round(watts, 3),
                MeasurementScope = scope,
                MeasurementType = MeasurementType.HardwareReported,
                Confidence = ConfidenceInfo.High(5.0, $"LibreHardwareMonitor ({hw.HardwareType}) hardware sensor"),
                SampleAge = TimeSpan.Zero,
                Status = SensorStatus.Ok,
                DiagnosticDetail = $"LHM {hw.HardwareType}/{s.Name}",
                ExtraMetrics = nodeMetrics.Count > 0 ? nodeMetrics : null
            });
        }
    }

    private bool IsLhmGpuSleeping(IHardware hw, Dictionary<ulong, double> gpuUtils)
    {
        foreach (var adapter in _gpuAdapters)
        {
            if (hw.Name.Contains(adapter.Name, StringComparison.OrdinalIgnoreCase) ||
                adapter.Name.Contains(hw.Name, StringComparison.OrdinalIgnoreCase))
            {
                double? util = gpuUtils.TryGetValue(adapter.Luid, out double u) ? u : null;
                return PassivePowerStateProbe.IsGpuSleepingPassive(adapter.PnpDeviceId, util, adapter.IsPrimaryDisplay);
            }
        }

        return false;
    }

    private bool IsLhmStorageSleeping(IHardware hw, out int? physicalDriveIndex)
    {
        physicalDriveIndex = null;
        // LHM Storage identifier is typically /nvme/0 or /hdd/1 or /ssd/2
        string id = hw.Identifier.ToString();
        int lastSlash = id.LastIndexOf('/');
        if (lastSlash >= 0 && int.TryParse(id[(lastSlash + 1)..], out int parsedIdx))
        {
            physicalDriveIndex = parsedIdx;
            double? busy = _diskBusyByModel.TryGetValue(hw.Name, out double b) ? b : null;
            return PassivePowerStateProbe.CheckStoragePowerMode(parsedIdx, busy) == StoragePowerMode.StandbySleeping;
        }

        return false;
    }

    private void InitializeDiskCounters()
    {
        try
        {
            if (!PerformanceCounterCategory.Exists("PhysicalDisk"))
            {
                return;
            }

            var cat = new PerformanceCounterCategory("PhysicalDisk");
            foreach (string inst in cat.GetInstanceNames())
            {
                if (string.Equals(inst, "_Total", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var pc = new PerformanceCounter("PhysicalDisk", "% Disk Time", inst, readOnly: true);
                _ = pc.NextValue();
                _diskBusyCounters[inst] = pc;
            }
        }
        catch
        {
            // Ignore counter initialization failures
        }
    }

    private void DisposeDiskCounters()
    {
        foreach (var pc in _diskBusyCounters.Values)
        {
            pc.Dispose();
        }
        _diskBusyCounters.Clear();
    }

    private Dictionary<string, double> SamplePhysicalDiskBusyMapLocked()
    {
        var map = new Dictionary<string, double>(_diskBusyCounters.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in _diskBusyCounters)
        {
            try
            {
                float v = kvp.Value.NextValue();
                if (!float.IsNaN(v) && !float.IsInfinity(v))
                {
                    map[kvp.Key] = v;
                }
            }
            catch
            {
            }
        }

        return map;
    }

    private void OpenComputerSafely()
    {
        try
        {
            // When non-Admin, CPU MSR / Motherboard SuperIO Ring0 access is blocked; skip opening
            // those subtrees to eliminate startup latency, memory footprint, and blocked per-tick probes.
            _computer = new Computer
            {
                IsCpuEnabled = _isElevated,
                IsGpuEnabled = true,
                IsMemoryEnabled = _isElevated,
                IsMotherboardEnabled = _isElevated,
                IsControllerEnabled = false,
                IsStorageEnabled = true,
                IsPsuEnabled = _isElevated,
                IsBatteryEnabled = true,
                IsNetworkEnabled = false
            };

            _computer.Open();
            _opened = true;
            _openError = null;
        }
        catch (Exception ex)
        {
            _opened = false;
            _ring0BlockedOrUnprivileged = true;
            _openError = $"LHM initialization degraded (HVCI/permissions): {ex.Message}";
        }
    }

    private void CloseComputerSafely()
    {
        if (_computer is not null)
        {
            try
            {
                _computer.Close();
            }
            catch
            {
                // Ignore close errors
            }
            _computer = null;
        }
        _opened = false;
    }

    private static bool IsGpuHardware(HardwareType type) =>
        type is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;

    private static (ComponentCategory Category, MeasurementScope Scope) MapPowerSensor(HardwareType hwType, string sensorName)
    {
        return hwType switch
        {
            HardwareType.Cpu when sensorName.Contains("Package", StringComparison.OrdinalIgnoreCase) =>
                (ComponentCategory.CpuPackage, MeasurementScope.CpuPackage),
            HardwareType.Cpu when sensorName.Contains("Core", StringComparison.OrdinalIgnoreCase) || sensorName.Contains("CCD", StringComparison.OrdinalIgnoreCase) =>
                (ComponentCategory.CpuCore, MeasurementScope.CpuCore),
            HardwareType.Cpu when sensorName.Contains("DRAM", StringComparison.OrdinalIgnoreCase) || sensorName.Contains("Memory", StringComparison.OrdinalIgnoreCase) =>
                (ComponentCategory.CpuDram, MeasurementScope.CpuDram),
            HardwareType.Cpu when sensorName.Contains("Graphics", StringComparison.OrdinalIgnoreCase) || sensorName.Contains("GT", StringComparison.OrdinalIgnoreCase) || sensorName.Contains("SoC", StringComparison.OrdinalIgnoreCase) =>
                (ComponentCategory.CpuIGpu, MeasurementScope.CpuUncore),
            HardwareType.Cpu => (ComponentCategory.CpuCore, MeasurementScope.CpuCore),

            HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel when sensorName.Contains("Memory", StringComparison.OrdinalIgnoreCase) || sensorName.Contains("VRAM", StringComparison.OrdinalIgnoreCase) =>
                (ComponentCategory.GpuVram, MeasurementScope.GpuVram),
            HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel when sensorName.Contains("Core", StringComparison.OrdinalIgnoreCase) || sensorName.Contains("GFX", StringComparison.OrdinalIgnoreCase) =>
                (ComponentCategory.GpuCore, MeasurementScope.GpuCore),
            HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel =>
                (ComponentCategory.GpuBoard, MeasurementScope.GpuBoard),

            HardwareType.Memory => (ComponentCategory.Ram, MeasurementScope.Component),
            HardwareType.Motherboard or HardwareType.SuperIO => (ComponentCategory.Motherboard, MeasurementScope.Component),
            HardwareType.Psu => (ComponentCategory.Psu, MeasurementScope.PcAc),
            HardwareType.Storage => (InferStorageCategory(sensorName), MeasurementScope.Component),
            HardwareType.Cooler => (ComponentCategory.CoolingPump, MeasurementScope.Component),
            HardwareType.Battery => (ComponentCategory.SystemTotal, MeasurementScope.SystemDc),
            _ => (ComponentCategory.Motherboard, MeasurementScope.Component)
        };
    }

    private static ComponentCategory MapDefaultHardwareCategory(HardwareType hwType, string name) => hwType switch
    {
        HardwareType.Cpu => ComponentCategory.CpuPackage,
        HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => ComponentCategory.GpuBoard,
        HardwareType.Memory => ComponentCategory.Ram,
        HardwareType.Storage => InferStorageCategory(name),
        HardwareType.Psu => ComponentCategory.Psu,
        HardwareType.Cooler => ComponentCategory.CoolingFan,
        _ => ComponentCategory.Motherboard
    };

    private static ComponentCategory InferStorageCategory(string name)
    {
        if (name.Contains("NVMe", StringComparison.OrdinalIgnoreCase))
        {
            return ComponentCategory.StorageNvme;
        }
        if (name.Contains("SSD", StringComparison.OrdinalIgnoreCase))
        {
            return ComponentCategory.StorageSataSsd;
        }
        return ComponentCategory.StorageHdd;
    }

    private static string SanitizeKey(string s) =>
        new string(s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');

    public void Dispose()
    {
        lock (_sync)
        {
            CloseComputerSafely();
            DisposeDiskCounters();
        }
    }
}
