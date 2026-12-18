using System.Diagnostics;
using System.Runtime.InteropServices;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Hardware;

/// <summary>
/// Intel iGPU and Arc discrete GPU telemetry provider.
/// Uses Windows GPU Engine counters + optional ControlLib.dll (Intel IGCL) runtime probe.
/// Explicitly classifies integrated iGPU under ComponentCategory.CpuIGpu / MeasurementScope.CpuUncore
/// so PowerEstimator avoids double-counting with RAPL CpuPackage.
/// </summary>
public sealed class IntelGpuProvider : IHardwareSensorProvider, IDisposable
{
    private readonly object _sync = new();
    private IReadOnlyList<GpuAdapterInfo> _intelAdapters = Array.Empty<GpuAdapterInfo>();
    private IntPtr _igclModule;
    private bool _igclAvailable;
    private bool _initialized;

    public string Name => "IntelGpuProvider";
    public int Priority => 85;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            RefreshAdapters();
            ProbeIgclLibrary();
            _initialized = true;
        }

        return Task.CompletedTask;
    }

    public Task HandleTopologyChangeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            RefreshAdapters();
            ReleaseIgcl();
            ProbeIgclLibrary();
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
                s.DiagnosticDetail ?? "Intel GPU telemetry"));
        }

        return entries;
    }

    public Task<IReadOnlyList<TelemetrySample>> PollAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        var ticks = Stopwatch.GetTimestamp();
        var results = new List<TelemetrySample>();

        var engineUtils = GpuEngineCounterReader.SampleUtilizationByLuid();

        lock (_sync)
        {
            if (!_initialized)
            {
                RefreshAdapters();
                ProbeIgclLibrary();
                _initialized = true;
            }

            if (_intelAdapters.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<TelemetrySample>>(results);
            }

            foreach (var adapter in _intelAdapters)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool isDiscreteArc = IsDiscreteIntelArc(adapter);
                string deviceId = $"gpu:intel:{adapter.DeviceId:X4}:{adapter.Luid:X16}";
                double? engineUtil = engineUtils.TryGetValue(adapter.Luid, out double u) ? u : null;

                if (isDiscreteArc &&
                    PassivePowerStateProbe.IsGpuSleepingPassive(adapter.PnpDeviceId, engineUtil, adapter.IsPrimaryDisplay))
                {
                    results.Add(new TelemetrySample
                    {
                        DeviceId = deviceId,
                        ComponentId = deviceId,
                        SensorId = $"{deviceId}:intel:board_power",
                        SensorName = $"{adapter.Name} (Intel Arc dGPU)",
                        Provider = Name,
                        Category = ComponentCategory.GpuBoard,
                        TimestampUtc = now,
                        MonotonicTicks = ticks,
                        PowerWatts = null,
                        MeasurementScope = MeasurementScope.GpuBoard,
                        MeasurementType = MeasurementType.Unavailable,
                        Confidence = ConfidenceInfo.None("Intel Arc dGPU is in D3 suspended state"),
                        SampleAge = TimeSpan.Zero,
                        Status = SensorStatus.Sleeping,
                        DiagnosticDetail = "Passive SetupAPI DEVPKEY_Device_PowerData indicates D3; skipped query to prevent wake-up"
                    });
                    continue;
                }

                var extra = new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["igcl_dll_loaded"] = _igclAvailable ? 1.0 : 0.0,
                    ["is_integrated_igpu"] = isDiscreteArc ? 0.0 : 1.0
                };
                if (engineUtil.HasValue)
                {
                    extra["gpu_utilization_pct"] = engineUtil.Value;
                }

                if (!isDiscreteArc)
                {
                    // Integrated iGPU power is already included inside CPU Package RAPL (PKG) via PP1.
                    // Emit CpuIGpu / CpuUncore scope metadata so PowerEstimator never double-counts it.
                    results.Add(new TelemetrySample
                    {
                        DeviceId = deviceId,
                        ComponentId = deviceId,
                        SensorId = $"{deviceId}:intel:igpu",
                        SensorName = $"{adapter.Name} (Integrated iGPU)",
                        Provider = Name,
                        Category = ComponentCategory.CpuIGpu,
                        TimestampUtc = now,
                        MonotonicTicks = ticks,
                        PowerWatts = null,
                        MeasurementScope = MeasurementScope.CpuUncore,
                        MeasurementType = MeasurementType.Unavailable,
                        Confidence = ConfidenceInfo.None("Integrated iGPU power is covered by WindowsEnergyMeter RAPL_Package0_PKG / PP1"),
                        SampleAge = TimeSpan.Zero,
                        Status = SensorStatus.Unsupported,
                        DiagnosticDetail = "CPU-integrated Intel iGPU scope (CpuUncore); excluded from P_DC when CpuPackage is active to prevent double-counting",
                        ExtraMetrics = extra
                    });
                }
                else
                {
                    results.Add(new TelemetrySample
                    {
                        DeviceId = deviceId,
                        ComponentId = deviceId,
                        SensorId = $"{deviceId}:intel:board_power",
                        SensorName = $"{adapter.Name} (Intel Arc GPU)",
                        Provider = Name,
                        Category = ComponentCategory.GpuBoard,
                        TimestampUtc = now,
                        MonotonicTicks = ticks,
                        PowerWatts = null,
                        MeasurementScope = MeasurementScope.GpuBoard,
                        MeasurementType = MeasurementType.Unavailable,
                        Confidence = ConfidenceInfo.None("Intel IGCL board power sensor not exposed directly; GPU Engine metrics captured"),
                        SampleAge = TimeSpan.Zero,
                        Status = SensorStatus.Unsupported,
                        DiagnosticDetail = _igclAvailable
                            ? "ControlLib.dll (IGCL) detected; GPU Engine utilization captured"
                            : "ControlLib.dll (IGCL) not found; GPU Engine utilization captured",
                        ExtraMetrics = extra
                    });
                }
            }
        }

        return Task.FromResult<IReadOnlyList<TelemetrySample>>(results);
    }

    private static bool IsDiscreteIntelArc(GpuAdapterInfo adapter)
    {
        if (adapter.Name.Contains("Arc", StringComparison.OrdinalIgnoreCase) &&
            !adapter.Name.Contains("Arc(TM) Graphics", StringComparison.OrdinalIgnoreCase))
        {
            // Discrete Arc cards have >= 2 GB dedicated VRAM; integrated Arc graphics on Meteor/Lunar Lake have small UMA.
            return adapter.DedicatedVramBytes >= 2L * 1024 * 1024 * 1024;
        }

        return adapter.DedicatedVramBytes >= 2L * 1024 * 1024 * 1024;
    }

    private void RefreshAdapters()
    {
        var all = GpuEngineCounterReader.EnumerateAdapters();
        _intelAdapters = all.Where(a => a.VendorId == GpuEngineCounterReader.VendorIntel).ToList();
    }

    private void ProbeIgclLibrary()
    {
        if (_intelAdapters.Count == 0)
        {
            return;
        }

        if (_igclModule == IntPtr.Zero && NativeLibrary.TryLoad("ControlLib.dll", out _igclModule))
        {
            _igclAvailable = NativeLibrary.TryGetExport(_igclModule, "ctlInit", out _);
        }
    }

    private void ReleaseIgcl()
    {
        if (_igclModule != IntPtr.Zero)
        {
            NativeLibrary.Free(_igclModule);
            _igclModule = IntPtr.Zero;
        }
        _igclAvailable = false;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            ReleaseIgcl();
        }
    }
}
