using System.Diagnostics;
using System.Runtime.InteropServices;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Hardware;

/// <summary>
/// AMD GPU telemetry provider with passive D3 power-state pre-check, runtime probe for
/// ADLX (amdadlx64.dll) and legacy ADL2 (atiadlxx.dll), plus Windows GPU Engine fallback.
/// </summary>
public sealed class AdlxGpuProvider : IHardwareSensorProvider, IDisposable
{
    private const int AdlOk = 0;
    private readonly object _sync = new();

    private IReadOnlyList<GpuAdapterInfo> _amdAdapters = Array.Empty<GpuAdapterInfo>();
    private IntPtr _adlxModule;
    private IntPtr _adlModule;
    private IntPtr _adlContext;
    private bool _initialized;

    private AdlxQueryVersionDelegate? _adlxQueryVersion;
    private Adl2MainControlCreateDelegate? _adlCreate;
    private Adl2MainControlDestroyDelegate? _adlDestroy;
    private Adl2AdapterNumberOfAdaptersGetDelegate? _adlGetAdapterCount;
    private Adl2Overdrive6CurrentPowerGetDelegate? _adlGetCurrentPower;

    public string Name => "AdlxGpuProvider";
    public int Priority => 90;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            RefreshAdapters();
            ProbeVendorLibraries();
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
            ReleaseVendorLibraries();
            ProbeVendorLibraries();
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
                SensorStatus.RequiresAdmin => SensorAvailability.RequiresAdmin,
                _ => SensorAvailability.Error
            };

            entries.Add(new SensorCapabilityEntry(
                Name,
                s.DeviceId,
                s.SensorName,
                s.Category,
                s.MeasurementScope,
                availability,
                s.DiagnosticDetail ?? "AMD ADLX/ADL GPU provider"));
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
                ProbeVendorLibraries();
                _initialized = true;
            }

            if (_amdAdapters.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<TelemetrySample>>(results);
            }

            for (int idx = 0; idx < _amdAdapters.Count; idx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var adapter = _amdAdapters[idx];
                string deviceId = $"gpu:amd:{adapter.DeviceId:X4}:{adapter.Luid:X16}";
                double? engineUtil = engineUtils.TryGetValue(adapter.Luid, out double u) ? u : null;

                // Passive D3 pre-check BEFORE calling ADLX/ADL
                if (PassivePowerStateProbe.IsGpuSleepingPassive(adapter.PnpDeviceId, engineUtil, adapter.IsPrimaryDisplay))
                {
                    results.Add(new TelemetrySample
                    {
                        DeviceId = deviceId,
                        ComponentId = deviceId,
                        SensorId = $"{deviceId}:adlx:board_power",
                        SensorName = $"{adapter.Name} (AMD GPU)",
                        Provider = Name,
                        Category = ComponentCategory.GpuBoard,
                        TimestampUtc = now,
                        MonotonicTicks = ticks,
                        PowerWatts = null,
                        MeasurementScope = MeasurementScope.GpuBoard,
                        MeasurementType = MeasurementType.Unavailable,
                        Confidence = ConfidenceInfo.None("AMD dGPU is in D3 suspended state"),
                        SampleAge = TimeSpan.Zero,
                        Status = SensorStatus.Sleeping,
                        DiagnosticDetail = "Passive SetupAPI DEVPKEY_Device_PowerData indicates D3; skipped ADLX/ADL query to prevent wake-up"
                    });
                    continue;
                }

                var extra = new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["adlx_dll_loaded"] = _adlxModule != IntPtr.Zero ? 1.0 : 0.0,
                    ["adl_dll_loaded"] = _adlModule != IntPtr.Zero ? 1.0 : 0.0
                };
                if (engineUtil.HasValue)
                {
                    extra["gpu_utilization_pct"] = engineUtil.Value;
                }

                // Try flat C ADL2 Overdrive6 power query if context is open
                double? adlWatts = TryReadAdlPowerWatts(idx);
                if (adlWatts.HasValue && adlWatts.Value > 0.0)
                {
                    results.Add(new TelemetrySample
                    {
                        DeviceId = deviceId,
                        ComponentId = deviceId,
                        SensorId = $"{deviceId}:adl:board_power",
                        SensorName = $"{adapter.Name} (AMD GPU Board)",
                        Provider = Name,
                        Category = ComponentCategory.GpuBoard,
                        TimestampUtc = now,
                        MonotonicTicks = ticks,
                        PowerWatts = Math.Round(adlWatts.Value, 2),
                        MeasurementScope = MeasurementScope.GpuBoard,
                        MeasurementType = MeasurementType.HardwareReported,
                        Confidence = ConfidenceInfo.High(5.0, "AMD ADL2 Overdrive power telemetry"),
                        SampleAge = TimeSpan.Zero,
                        Status = SensorStatus.Ok,
                        DiagnosticDetail = "ADL2_Overdrive6_CurrentPower_Get hardware power reading",
                        ExtraMetrics = extra
                    });
                    continue;
                }

                // If ADLX/ADL direct reading unavailable here, provide utilization metrics & mark Unsupported
                // (LibreHardwareMonitorProvider also exposes RDNA ADLX/ADL sensors when available).
                bool isApuIntegrated = adapter.DedicatedVramBytes <= 512L * 1024 * 1024 &&
                                       adapter.Name.Contains("Graphics", StringComparison.OrdinalIgnoreCase);

                results.Add(new TelemetrySample
                {
                    DeviceId = deviceId,
                    ComponentId = deviceId,
                    SensorId = $"{deviceId}:adlx:board_power",
                    SensorName = $"{adapter.Name} (AMD GPU)",
                    Provider = Name,
                    Category = isApuIntegrated ? ComponentCategory.CpuIGpu : ComponentCategory.GpuBoard,
                    TimestampUtc = now,
                    MonotonicTicks = ticks,
                    PowerWatts = null,
                    MeasurementScope = isApuIntegrated ? MeasurementScope.CpuUncore : MeasurementScope.GpuBoard,
                    MeasurementType = MeasurementType.Unavailable,
                    Confidence = ConfidenceInfo.None("AMD direct board power telemetry not exposed by ADL2/ADLX probe"),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.Unsupported,
                    DiagnosticDetail = _adlxModule != IntPtr.Zero
                        ? "amdadlx64.dll detected; deferring to LHM ADLX/GPU Engine telemetry without forced estimate"
                        : "amdadlx64.dll and ADL2 power query unavailable; GPU Engine utilization captured",
                    ExtraMetrics = extra
                });
            }
        }

        return Task.FromResult<IReadOnlyList<TelemetrySample>>(results);
    }

    private void RefreshAdapters()
    {
        var all = GpuEngineCounterReader.EnumerateAdapters();
        _amdAdapters = all.Where(a => a.VendorId == GpuEngineCounterReader.VendorAmd).ToList();
    }

    private void ProbeVendorLibraries()
    {
        if (_amdAdapters.Count == 0)
        {
            return;
        }

        if (_adlxModule == IntPtr.Zero && NativeLibrary.TryLoad("amdadlx64.dll", out _adlxModule))
        {
            if (NativeLibrary.TryGetExport(_adlxModule, "ADLXQueryVersion", out IntPtr verPtr))
            {
                _adlxQueryVersion = Marshal.GetDelegateForFunctionPointer<AdlxQueryVersionDelegate>(verPtr);
                try
                {
                    _ = _adlxQueryVersion(out _);
                }
                catch
                {
                    // Ignore probe exception cleanly
                }
            }
        }

        if (_adlModule == IntPtr.Zero && NativeLibrary.TryLoad("atiadlxx.dll", out _adlModule))
        {
            _adlCreate = NativeLibrary.TryGetExport(_adlModule, "ADL2_Main_Control_Create", out IntPtr pCreate)
                ? Marshal.GetDelegateForFunctionPointer<Adl2MainControlCreateDelegate>(pCreate)
                : null;
            _adlDestroy = NativeLibrary.TryGetExport(_adlModule, "ADL2_Main_Control_Destroy", out IntPtr pDestroy)
                ? Marshal.GetDelegateForFunctionPointer<Adl2MainControlDestroyDelegate>(pDestroy)
                : null;
            _adlGetAdapterCount = NativeLibrary.TryGetExport(_adlModule, "ADL2_Adapter_NumberOfAdapters_Get", out IntPtr pCount)
                ? Marshal.GetDelegateForFunctionPointer<Adl2AdapterNumberOfAdaptersGetDelegate>(pCount)
                : null;
            _adlGetCurrentPower = NativeLibrary.TryGetExport(_adlModule, "ADL2_Overdrive6_CurrentPower_Get", out IntPtr pPwr)
                ? Marshal.GetDelegateForFunctionPointer<Adl2Overdrive6CurrentPowerGetDelegate>(pPwr)
                : null;

            if (_adlCreate is not null)
            {
                try
                {
                    int rc = _adlCreate(AdlAllocCallback, 1, out _adlContext);
                    if (rc != AdlOk)
                    {
                        _adlContext = IntPtr.Zero;
                    }
                }
                catch
                {
                    _adlContext = IntPtr.Zero;
                }
            }
        }
    }

    private double? TryReadAdlPowerWatts(int adapterIndex)
    {
        if (_adlContext == IntPtr.Zero || _adlGetCurrentPower is null || _adlGetAdapterCount is null)
        {
            return null;
        }

        try
        {
            if (_adlGetAdapterCount(_adlContext, out int count) != AdlOk || adapterIndex >= count)
            {
                return null;
            }

            // ADL Overdrive6 returns power in 1/256 watts (8.8 fixed point).
            int rc = _adlGetCurrentPower(_adlContext, adapterIndex, 0, out int power256);
            if (rc == AdlOk && power256 > 0)
            {
                return power256 / 256.0;
            }
        }
        catch
        {
            // Ignore native ADL exceptions cleanly.
        }

        return null;
    }

    private static IntPtr AdlMainMemoryAlloc(int size) => Marshal.AllocHGlobal(size);

    private static readonly AdlMainMemoryAllocDelegate AdlAllocCallback = AdlMainMemoryAlloc;

    private void ReleaseVendorLibraries()
    {
        if (_adlContext != IntPtr.Zero && _adlDestroy is not null)
        {
            try
            {
                _adlDestroy(_adlContext);
            }
            catch
            {
                // Ignore cleanup failure
            }
            _adlContext = IntPtr.Zero;
        }

        if (_adlModule != IntPtr.Zero)
        {
            NativeLibrary.Free(_adlModule);
            _adlModule = IntPtr.Zero;
        }

        if (_adlxModule != IntPtr.Zero)
        {
            NativeLibrary.Free(_adlxModule);
            _adlxModule = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            ReleaseVendorLibraries();
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AdlMainMemoryAllocDelegate(int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlxQueryVersionDelegate(out ulong version);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2MainControlCreateDelegate(AdlMainMemoryAllocDelegate callback, int enumConnectedAdapters, out IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2MainControlDestroyDelegate(IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2AdapterNumberOfAdaptersGetDelegate(IntPtr context, out int numAdapters);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2Overdrive6CurrentPowerGetDelegate(IntPtr context, int adapterIndex, int powerType, out int currentValue);
}
