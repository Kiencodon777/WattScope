using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Hardware;

/// <summary>
/// NVIDIA GPU telemetry via runtime-loaded nvml.dll (zero bundled proprietary DLLs).
/// Performs passive D3/GPU-Engine pre-checks before querying NVML so sleeping secondary dGPUs
/// are never woken. Handles NVML_ERROR_NOT_SUPPORTED (e.g. GTX 1050 Ti) via bounded estimation
/// and NVML_ERROR_GPU_IS_LOST via exponential backoff TDR re-initialization.
/// </summary>
public sealed class NvmlGpuProvider : IHardwareSensorProvider, IDisposable
{
    private const int NvmlSuccess = 0;
    private const int NvmlErrorNotSupported = 3;
    private const int NvmlErrorGpuIsLost = 15;
    private const int NvmlErrorResetRequired = 16;

    private const int NvmlClockGraphics = 0;
    private const int NvmlClockMem = 2;
    private const int NvmlTempGpu = 0;
    private const int NvmlTotalPowerSamples = 0;
    private const int NvmlValueTypeDouble = 0;
    private const int NvmlValueTypeUnsignedInt = 1;
    private const int NvmlValueTypeUnsignedLong = 2;
    private const int NvmlValueTypeUnsignedLongLong = 3;
    private const int NvmlValueTypeSignedLongLong = 4;
    private const ulong PowerSampleFreshnessWindowUs = 5_000_000UL;

    private readonly object _sync = new();
    private readonly Dictionary<IntPtr, ulong> _lastPowerSampleTimestampUs = new();
    private IntPtr _nvmlHandle;
    private bool _nvmlInitialized;
    private bool _dllAvailable;
    private IReadOnlyList<GpuAdapterInfo> _nvidiaAdapters = Array.Empty<GpuAdapterInfo>();

    private DateTimeOffset _tdrBackoffUntilUtc = DateTimeOffset.MinValue;
    private int _tdrFailureCount;

    private NvmlInitV2Delegate? _nvmlInitV2;
    private NvmlShutdownDelegate? _nvmlShutdown;
    private NvmlDeviceGetCountV2Delegate? _nvmlDeviceGetCountV2;
    private NvmlDeviceGetHandleByIndexV2Delegate? _nvmlDeviceGetHandleByIndexV2;
    private NvmlDeviceGetNameDelegate? _nvmlDeviceGetName;
    private NvmlDeviceGetPowerUsageDelegate? _nvmlDeviceGetPowerUsage;
    private NvmlDeviceGetEnforcedPowerLimitDelegate? _nvmlDeviceGetEnforcedPowerLimit;
    private NvmlDeviceGetPowerManagementLimitDelegate? _nvmlDeviceGetPowerManagementLimit;
    private NvmlDeviceGetUtilizationRatesDelegate? _nvmlDeviceGetUtilizationRates;
    private NvmlDeviceGetClockInfoDelegate? _nvmlDeviceGetClockInfo;
    private NvmlDeviceGetMaxClockInfoDelegate? _nvmlDeviceGetMaxClockInfo;
    private NvmlDeviceGetTemperatureDelegate? _nvmlDeviceGetTemperature;
    private NvmlDeviceGetFanSpeedDelegate? _nvmlDeviceGetFanSpeed;
    private NvmlDeviceGetPciInfoV3Delegate? _nvmlDeviceGetPciInfoV3;
    private NvmlDeviceGetSamplesDelegate? _nvmlDeviceGetSamples;

    public string Name => "NvmlGpuProvider";
    public int Priority => 95;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            RefreshAdapters();
            EnsureNvmlLoadedAndInitialized(allowDuringBackoff: true);
        }

        return Task.CompletedTask;
    }

    public Task HandleTopologyChangeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            RefreshAdapters();
            ShutdownNvmlInternal();
            _tdrFailureCount = 0;
            _tdrBackoffUntilUtc = DateTimeOffset.MinValue;
            EnsureNvmlLoadedAndInitialized(allowDuringBackoff: true);
        }

        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<SensorCapabilityEntry>> DiscoverCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        var samples = await PollAsync(cancellationToken).ConfigureAwait(false);
        var capabilities = new List<SensorCapabilityEntry>(samples.Count);

        foreach (var sample in samples)
        {
            var availability = sample.Status switch
            {
                SensorStatus.Ok => sample.MeasurementType == MeasurementType.Estimated
                    ? SensorAvailability.EstimatedOnly
                    : SensorAvailability.Available,
                SensorStatus.Sleeping => SensorAvailability.Sleeping,
                SensorStatus.Unsupported => SensorAvailability.Unsupported,
                SensorStatus.RequiresAdmin => SensorAvailability.RequiresAdmin,
                _ => SensorAvailability.Error
            };

            capabilities.Add(new SensorCapabilityEntry(
                Name,
                sample.DeviceId,
                sample.SensorName,
                sample.Category,
                sample.MeasurementScope,
                availability,
                sample.DiagnosticDetail ?? "NVIDIA NVML GPU telemetry"));
        }

        return capabilities;
    }

    public Task<IReadOnlyList<TelemetrySample>> PollAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var now = DateTimeOffset.UtcNow;
        var ticks = Stopwatch.GetTimestamp();
        var results = new List<TelemetrySample>();

        var gpuEngineUtils = GpuEngineCounterReader.SampleUtilizationByLuid();

        lock (_sync)
        {
            if (_nvidiaAdapters.Count == 0)
            {
                RefreshAdapters();
            }

            if (_nvidiaAdapters.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<TelemetrySample>>(results);
            }

            // Passive D3 check BEFORE touching NVML so sleeping secondary NVIDIA GPUs stay asleep.
            var activeAdapters = new List<(GpuAdapterInfo Adapter, double? EngineUtil)>();
            foreach (var adapter in _nvidiaAdapters)
            {
                double? engineUtil = gpuEngineUtils.TryGetValue(adapter.Luid, out double u) ? u : null;
                if (PassivePowerStateProbe.IsGpuSleepingPassive(adapter.PnpDeviceId, engineUtil, adapter.IsPrimaryDisplay))
                {
                    results.Add(new TelemetrySample
                    {
                        DeviceId = BuildDeviceId(adapter),
                        ComponentId = BuildDeviceId(adapter),
                        SensorId = $"{BuildDeviceId(adapter)}:nvml:board_power",
                        SensorName = $"{adapter.Name} (GPU Board)",
                        Provider = Name,
                        Category = ComponentCategory.GpuBoard,
                        TimestampUtc = now,
                        MonotonicTicks = ticks,
                        PowerWatts = null,
                        MeasurementScope = MeasurementScope.GpuBoard,
                        MeasurementType = MeasurementType.Unavailable,
                        Confidence = ConfidenceInfo.None("GPU is in D3 suspended power state"),
                        SampleAge = TimeSpan.Zero,
                        Status = SensorStatus.Sleeping,
                        DiagnosticDetail = "Passive SetupAPI DEVPKEY_Device_PowerData indicates D3; skipped NVML query to avoid waking GPU"
                    });
                }
                else
                {
                    activeAdapters.Add((adapter, engineUtil));
                }
            }

            if (activeAdapters.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<TelemetrySample>>(results);
            }

            // Check TDR backoff window
            if (now < _tdrBackoffUntilUtc)
            {
                foreach (var (adapter, _) in activeAdapters)
                {
                    results.Add(new TelemetrySample
                    {
                        DeviceId = BuildDeviceId(adapter),
                        ComponentId = BuildDeviceId(adapter),
                        SensorId = $"{BuildDeviceId(adapter)}:nvml:board_power",
                        SensorName = $"{adapter.Name} (GPU Board)",
                        Provider = Name,
                        Category = ComponentCategory.GpuBoard,
                        TimestampUtc = now,
                        MonotonicTicks = ticks,
                        PowerWatts = null,
                        MeasurementScope = MeasurementScope.GpuBoard,
                        MeasurementType = MeasurementType.Unavailable,
                        Confidence = ConfidenceInfo.None("NVML TDR recovery backoff active"),
                        SampleAge = TimeSpan.Zero,
                        Status = SensorStatus.Disconnected,
                        DiagnosticDetail = $"NVML TDR recovery backoff active until {_tdrBackoffUntilUtc:O}"
                    });
                }

                return Task.FromResult<IReadOnlyList<TelemetrySample>>(results);
            }

            if (!_nvmlInitialized)
            {
                EnsureNvmlLoadedAndInitialized(allowDuringBackoff: false);
            }

            if (!_dllAvailable || !_nvmlInitialized || _nvmlDeviceGetCountV2 is null || _nvmlDeviceGetHandleByIndexV2 is null)
            {
                foreach (var (adapter, engineUtil) in activeAdapters)
                {
                    results.Add(BuildFallbackEngineOnlySample(adapter, engineUtil, now, ticks,
                        _dllAvailable ? "NVML initialization failed or GPU lost" : "nvml.dll not found on system"));
                }

                return Task.FromResult<IReadOnlyList<TelemetrySample>>(results);
            }

            int countRc = _nvmlDeviceGetCountV2(out uint deviceCount);
            if (IsTdrError(countRc))
            {
                TriggerTdrBackoff(now);
                foreach (var (adapter, _) in activeAdapters)
                {
                    results.Add(BuildDisconnectedSample(adapter, now, ticks, $"nvmlDeviceGetCount_v2 returned TDR error ({countRc})"));
                }

                return Task.FromResult<IReadOnlyList<TelemetrySample>>(results);
            }

            if (countRc != NvmlSuccess || deviceCount == 0)
            {
                foreach (var (adapter, engineUtil) in activeAdapters)
                {
                    results.Add(BuildFallbackEngineOnlySample(adapter, engineUtil, now, ticks, $"nvmlDeviceGetCount_v2 rc={countRc}, count={deviceCount}"));
                }

                return Task.FromResult<IReadOnlyList<TelemetrySample>>(results);
            }

            // Query active NVML handles and match against active adapters
            var nvmlHandles = new List<(uint Index, IntPtr Handle, string Name, uint PciDeviceId)>();
            for (uint i = 0; i < deviceCount; i++)
            {
                int hRc = _nvmlDeviceGetHandleByIndexV2(i, out IntPtr devHandle);
                if (IsTdrError(hRc))
                {
                    TriggerTdrBackoff(now);
                    foreach (var (adapter, _) in activeAdapters)
                    {
                        results.Add(BuildDisconnectedSample(adapter, now, ticks, $"nvmlDeviceGetHandleByIndex_v2 returned TDR error ({hRc})"));
                    }
                    return Task.FromResult<IReadOnlyList<TelemetrySample>>(results);
                }

                if (hRc != NvmlSuccess || devHandle == IntPtr.Zero)
                {
                    continue;
                }

                string devName = ReadNvmlName(devHandle);
                uint pciDev = ReadNvmlPciDeviceId(devHandle);
                nvmlHandles.Add((i, devHandle, devName, pciDev));
            }

            foreach (var (adapter, engineUtil) in activeAdapters)
            {
                var matched = MatchNvmlHandle(adapter, nvmlHandles);
                if (matched.Handle == IntPtr.Zero)
                {
                    results.Add(BuildFallbackEngineOnlySample(adapter, engineUtil, now, ticks, "No matching NVML device handle found"));
                    continue;
                }

                var sample = PollSingleNvmlDevice(adapter, matched.Handle, engineUtil, now, ticks, out bool tdrTriggered);
                results.Add(sample);
                if (tdrTriggered)
                {
                    TriggerTdrBackoff(now);
                    break;
                }
            }
        }

        return Task.FromResult<IReadOnlyList<TelemetrySample>>(results);
    }

    private TelemetrySample PollSingleNvmlDevice(
        GpuAdapterInfo adapter,
        IntPtr devHandle,
        double? engineUtilPercent,
        DateTimeOffset now,
        long ticks,
        out bool tdrTriggered)
    {
        tdrTriggered = false;
        string deviceId = BuildDeviceId(adapter);

        var metrics = new Dictionary<string, double>(StringComparer.Ordinal);
        if (engineUtilPercent.HasValue)
        {
            metrics["windows_gpu_engine_pct"] = engineUtilPercent.Value;
        }

        // Gather clocks, utilization, temperature, fan, enforced power limit
        double? utilGpuPct = engineUtilPercent;
        double? utilMemPct = null;
        if (_nvmlDeviceGetUtilizationRates is not null &&
            _nvmlDeviceGetUtilizationRates(devHandle, out NvmlUtilization util) == NvmlSuccess)
        {
            utilGpuPct = util.Gpu;
            utilMemPct = util.Memory;
            metrics["gpu_utilization_pct"] = util.Gpu;
            metrics["memory_utilization_pct"] = util.Memory;
        }
        else if (engineUtilPercent.HasValue)
        {
            metrics["gpu_utilization_pct"] = engineUtilPercent.Value;
        }

        double? coreClockMhz = null;
        if (_nvmlDeviceGetClockInfo is not null &&
            _nvmlDeviceGetClockInfo(devHandle, NvmlClockGraphics, out uint gfxClock) == NvmlSuccess)
        {
            coreClockMhz = gfxClock;
            metrics["core_clock_mhz"] = gfxClock;
        }

        double? maxBoostMhz = null;
        if (_nvmlDeviceGetMaxClockInfo is not null &&
            _nvmlDeviceGetMaxClockInfo(devHandle, NvmlClockGraphics, out uint maxGfxClock) == NvmlSuccess &&
            maxGfxClock > 0)
        {
            maxBoostMhz = maxGfxClock;
            metrics["max_boost_clock_mhz"] = maxGfxClock;
        }

        if (_nvmlDeviceGetClockInfo is not null &&
            _nvmlDeviceGetClockInfo(devHandle, NvmlClockMem, out uint memClock) == NvmlSuccess)
        {
            metrics["memory_clock_mhz"] = memClock;
        }

        double clockRatio = 0.25;
        if (coreClockMhz.HasValue && maxBoostMhz.HasValue && maxBoostMhz.Value > 0)
        {
            clockRatio = Math.Clamp(coreClockMhz.Value / maxBoostMhz.Value, 0.0, 1.0);
        }
        metrics["clock_ratio"] = clockRatio;

        if (_nvmlDeviceGetTemperature is not null &&
            _nvmlDeviceGetTemperature(devHandle, NvmlTempGpu, out uint tempC) == NvmlSuccess)
        {
            metrics["temperature_c"] = tempC;
        }

        if (_nvmlDeviceGetFanSpeed is not null &&
            _nvmlDeviceGetFanSpeed(devHandle, out uint fanPct) == NvmlSuccess)
        {
            metrics["fan_speed_pct"] = fanPct;
        }

        double? enforcedLimitWatts = null;
        if (_nvmlDeviceGetEnforcedPowerLimit is not null &&
            _nvmlDeviceGetEnforcedPowerLimit(devHandle, out uint enforcedMw) == NvmlSuccess &&
            enforcedMw > 0)
        {
            enforcedLimitWatts = enforcedMw / 1000.0;
        }
        else if (_nvmlDeviceGetPowerManagementLimit is not null &&
                 _nvmlDeviceGetPowerManagementLimit(devHandle, out uint mgmtMw) == NvmlSuccess &&
                 mgmtMw > 0)
        {
            enforcedLimitWatts = mgmtMw / 1000.0;
        }

        if (enforcedLimitWatts.HasValue)
        {
            metrics["enforced_power_limit_watts"] = enforcedLimitWatts.Value;
        }

        // Now query real board power usage (milliwatts)
        uint powerMw = 0;
        int powerRc = _nvmlDeviceGetPowerUsage is not null
            ? _nvmlDeviceGetPowerUsage(devHandle, out powerMw)
            : NvmlErrorNotSupported;

        if (powerRc == NvmlSuccess)
        {
            double watts = powerMw / 1000.0;
            metrics["nvml_power_supported"] = 1.0;

            return new TelemetrySample
            {
                DeviceId = deviceId,
                ComponentId = deviceId,
                SensorId = $"{deviceId}:nvml:board_power",
                SensorName = $"{adapter.Name} (GPU Board)",
                Provider = Name,
                Category = ComponentCategory.GpuBoard,
                TimestampUtc = now,
                MonotonicTicks = ticks,
                PowerWatts = watts,
                MeasurementScope = MeasurementScope.GpuBoard,
                MeasurementType = MeasurementType.HardwareReported,
                Confidence = ConfidenceInfo.High(3.0, "NVIDIA NVML direct board power shunt telemetry"),
                SampleAge = TimeSpan.Zero,
                Status = SensorStatus.Ok,
                DiagnosticDetail = "nvmlDeviceGetPowerUsage returned direct hardware board power",
                ExtraMetrics = metrics
            };
        }

        if (IsTdrError(powerRc))
        {
            tdrTriggered = true;
            return BuildDisconnectedSample(adapter, now, ticks, $"nvmlDeviceGetPowerUsage returned TDR error ({powerRc})");
        }

        // NVML_ERROR_NOT_SUPPORTED (e.g., GTX 1050 Ti bus-powered cards lacking onboard shunt)
        metrics["nvml_power_supported"] = 0.0;

        if (powerRc == NvmlErrorNotSupported)
        {
            double pLimitBound = enforcedLimitWatts ?? 75.0;
            double pIdleBound = ComputeIdleBaselineWatts(pLimitBound);

            // Step 1: Probe nvmlDeviceGetSamples(NVML_TOTAL_POWER_SAMPLES = 0) and validate <= 5s freshness + [P_idle, P_limit]
            if (TryQueryTotalPowerSamples(devHandle, now, pIdleBound, pLimitBound, out double sampledWatts))
            {
                metrics["nvml_power_samples_supported"] = 1.0;
                metrics["idle_baseline_watts"] = pIdleBound;
                return new TelemetrySample
                {
                    DeviceId = deviceId,
                    ComponentId = deviceId,
                    SensorId = $"{deviceId}:nvml:board_power",
                    SensorName = $"{adapter.Name} (GPU Board)",
                    Provider = Name,
                    Category = ComponentCategory.GpuBoard,
                    TimestampUtc = now,
                    MonotonicTicks = ticks,
                    PowerWatts = Math.Round(sampledWatts, 2),
                    MeasurementScope = MeasurementScope.GpuBoard,
                    MeasurementType = MeasurementType.HardwareReported,
                    Confidence = ConfidenceInfo.High(5.0, "NVIDIA NVML nvmlDeviceGetSamples total power telemetry"),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.Ok,
                    DiagnosticDetail = $"nvmlDeviceGetSamples(NVML_TOTAL_POWER_SAMPLES) returned fresh hardware sample ({sampledWatts:F2} W)",
                    ExtraMetrics = metrics
                };
            }

            metrics["nvml_power_samples_supported"] = 0.0;

            // Step 2: Refined voltage-frequency u_eff bounded Estimated model (never TDP as instant power)
            if (enforcedLimitWatts.HasValue && utilGpuPct.HasValue)
            {
                double pLimit = enforcedLimitWatts.Value;
                double pEst = EstimateBoundedGpuWatts(pLimit, utilGpuPct.Value, utilMemPct, clockRatio, out double pIdle, out double uEff);

                metrics["idle_baseline_watts"] = pIdle;
                metrics["effective_utilization"] = Math.Round(uEff, 4);
                metrics["estimated_board_watts"] = Math.Round(pEst, 2);

                return new TelemetrySample
                {
                    DeviceId = deviceId,
                    ComponentId = deviceId,
                    SensorId = $"{deviceId}:nvml:board_power",
                    SensorName = $"{adapter.Name} (GPU Board Estimated)",
                    Provider = Name,
                    Category = ComponentCategory.GpuBoard,
                    TimestampUtc = now,
                    MonotonicTicks = ticks,
                    PowerWatts = Math.Round(pEst, 2),
                    MeasurementScope = MeasurementScope.GpuBoard,
                    MeasurementType = MeasurementType.Estimated,
                    Confidence = ConfidenceInfo.Medium(
                        20.0,
                        $"NVML power shunt & samples unsupported; refined voltage-frequency u_eff={uEff:F2} bounded model [P_idle={pIdle:F1}W .. EnforcedLimit={pLimit:F1}W], never raw TDP"),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.Ok,
                    DiagnosticDetail = $"NVML_ERROR_NOT_SUPPORTED on shunt & samples; refined u_eff model (P_est={pEst:F2} W, u_eff={uEff:F3}, limit={pLimit:F1} W)",
                    ExtraMetrics = metrics
                };
            }
        }

        return new TelemetrySample
        {
            DeviceId = deviceId,
            ComponentId = deviceId,
            SensorId = $"{deviceId}:nvml:board_power",
            SensorName = $"{adapter.Name} (GPU Board)",
            Provider = Name,
            Category = ComponentCategory.GpuBoard,
            TimestampUtc = now,
            MonotonicTicks = ticks,
            PowerWatts = null,
            MeasurementScope = MeasurementScope.GpuBoard,
            MeasurementType = MeasurementType.Unavailable,
            Confidence = ConfidenceInfo.None($"NVML power query returned rc={powerRc}"),
            SampleAge = TimeSpan.Zero,
            Status = powerRc == NvmlErrorNotSupported ? SensorStatus.Unsupported : SensorStatus.Faulted,
            DiagnosticDetail = $"nvmlDeviceGetPowerUsage failed with code {powerRc}",
            ExtraMetrics = metrics
        };
    }

    private void RefreshAdapters()
    {
        var all = GpuEngineCounterReader.EnumerateAdapters();
        _nvidiaAdapters = all.Where(a => a.VendorId == GpuEngineCounterReader.VendorNvidia).ToList();
    }

    private void EnsureNvmlLoadedAndInitialized(bool allowDuringBackoff)
    {
        if (!allowDuringBackoff && DateTimeOffset.UtcNow < _tdrBackoffUntilUtc)
        {
            return;
        }

        if (_nvmlHandle == IntPtr.Zero)
        {
            if (!TryLoadNvmlLibrary(out _nvmlHandle))
            {
                _dllAvailable = false;
                return;
            }

            _dllAvailable = true;
            BindDelegates(_nvmlHandle);
        }

        if (_nvmlInitV2 is not null && !_nvmlInitialized)
        {
            int rc = _nvmlInitV2();
            if (rc == NvmlSuccess)
            {
                _nvmlInitialized = true;
                _tdrFailureCount = 0;
            }
            else if (IsTdrError(rc))
            {
                TriggerTdrBackoff(DateTimeOffset.UtcNow);
            }
        }
    }

    private static bool TryLoadNvmlLibrary(out IntPtr handle)
    {
        if (NativeLibrary.TryLoad("nvml.dll", out handle))
        {
            return true;
        }

        string nvsmiPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "NVIDIA Corporation",
            "NVSMI",
            "nvml.dll");

        return File.Exists(nvsmiPath) && NativeLibrary.TryLoad(nvsmiPath, out handle);
    }

    private void BindDelegates(IntPtr handle)
    {
        _nvmlInitV2 = GetOptionalDelegate<NvmlInitV2Delegate>(handle, "nvmlInit_v2");
        _nvmlShutdown = GetOptionalDelegate<NvmlShutdownDelegate>(handle, "nvmlShutdown");
        _nvmlDeviceGetCountV2 = GetOptionalDelegate<NvmlDeviceGetCountV2Delegate>(handle, "nvmlDeviceGetCount_v2");
        _nvmlDeviceGetHandleByIndexV2 = GetOptionalDelegate<NvmlDeviceGetHandleByIndexV2Delegate>(handle, "nvmlDeviceGetHandleByIndex_v2");
        _nvmlDeviceGetName = GetOptionalDelegate<NvmlDeviceGetNameDelegate>(handle, "nvmlDeviceGetName");
        _nvmlDeviceGetPowerUsage = GetOptionalDelegate<NvmlDeviceGetPowerUsageDelegate>(handle, "nvmlDeviceGetPowerUsage");
        _nvmlDeviceGetEnforcedPowerLimit = GetOptionalDelegate<NvmlDeviceGetEnforcedPowerLimitDelegate>(handle, "nvmlDeviceGetEnforcedPowerLimit");
        _nvmlDeviceGetPowerManagementLimit = GetOptionalDelegate<NvmlDeviceGetPowerManagementLimitDelegate>(handle, "nvmlDeviceGetPowerManagementLimit");
        _nvmlDeviceGetUtilizationRates = GetOptionalDelegate<NvmlDeviceGetUtilizationRatesDelegate>(handle, "nvmlDeviceGetUtilizationRates");
        _nvmlDeviceGetClockInfo = GetOptionalDelegate<NvmlDeviceGetClockInfoDelegate>(handle, "nvmlDeviceGetClockInfo");
        _nvmlDeviceGetMaxClockInfo = GetOptionalDelegate<NvmlDeviceGetMaxClockInfoDelegate>(handle, "nvmlDeviceGetMaxClockInfo");
        _nvmlDeviceGetTemperature = GetOptionalDelegate<NvmlDeviceGetTemperatureDelegate>(handle, "nvmlDeviceGetTemperature");
        _nvmlDeviceGetFanSpeed = GetOptionalDelegate<NvmlDeviceGetFanSpeedDelegate>(handle, "nvmlDeviceGetFanSpeed");
        _nvmlDeviceGetPciInfoV3 = GetOptionalDelegate<NvmlDeviceGetPciInfoV3Delegate>(handle, "nvmlDeviceGetPciInfo_v3");
        _nvmlDeviceGetSamples = GetOptionalDelegate<NvmlDeviceGetSamplesDelegate>(handle, "nvmlDeviceGetSamples");
    }

    public static double ComputeIdleBaselineWatts(double pLimit) =>
        pLimit <= 80.0 ? 6.5 : Math.Clamp(pLimit * 0.09, 4.0, 20.0);

    public static double EstimateBoundedGpuWatts(
        double pLimit,
        double utilGpuPct,
        double? utilMemPct,
        double clockRatio,
        out double pIdle,
        out double uEff)
    {
        pIdle = ComputeIdleBaselineWatts(pLimit);
        double uGpu = Math.Clamp(utilGpuPct / 100.0, 0.0, 1.0);
        double uMem = utilMemPct.HasValue ? Math.Clamp(utilMemPct.Value / 100.0, 0.0, 1.0) : 0.0;
        double rClk = Math.Clamp(clockRatio, 0.0, 1.0);

        uEff = Math.Clamp(
            0.70 * uGpu + 0.15 * uMem + 0.15 * Math.Pow(rClk, 2.0) * Math.Max(0.25, uGpu + 0.20),
            0.0,
            1.0);

        double pEst = pIdle + (pLimit - pIdle) * Math.Pow(uEff, 0.92);
        return Math.Clamp(pEst, pIdle, pLimit);
    }

    public static bool TrySelectFreshValidPowerSample(
        IReadOnlyList<(ulong TimestampUs, double Watts)> samples,
        ulong nowUnixUs,
        double pIdle,
        double pLimit,
        out double selectedWatts,
        out ulong newestTimestampUs)
    {
        selectedWatts = 0.0;
        newestTimestampUs = 0;

        if (samples.Count == 0)
        {
            return false;
        }

        ulong bestTs = 0;
        double bestWatts = 0.0;
        bool found = false;

        foreach (var (tsUs, watts) in samples)
        {
            if (tsUs == 0 || !double.IsFinite(watts) || watts <= 0.0)
            {
                continue;
            }

            if (watts < pIdle || watts > pLimit)
            {
                continue;
            }

            // Freshness check: NVML sample timestamp is in microseconds since Unix epoch.
            // Reject stale (> 5s old) or far-future timestamps (> 5s ahead).
            if (nowUnixUs > tsUs && (nowUnixUs - tsUs) > PowerSampleFreshnessWindowUs)
            {
                continue;
            }
            if (tsUs > nowUnixUs && (tsUs - nowUnixUs) > PowerSampleFreshnessWindowUs)
            {
                continue;
            }

            if (!found || tsUs >= bestTs)
            {
                bestTs = tsUs;
                bestWatts = watts;
                found = true;
            }
        }

        if (!found)
        {
            return false;
        }

        selectedWatts = bestWatts;
        newestTimestampUs = bestTs;
        return true;
    }

    private bool TryQueryTotalPowerSamples(
        IntPtr devHandle,
        DateTimeOffset now,
        double pIdle,
        double pLimit,
        out double watts)
    {
        watts = 0.0;
        if (_nvmlDeviceGetSamples is null)
        {
            return false;
        }

        ulong lastSeenUs = _lastPowerSampleTimestampUs.TryGetValue(devHandle, out var prev) ? prev : 0UL;
        uint sampleCount = 0;
        int rcCount = _nvmlDeviceGetSamples(devHandle, NvmlTotalPowerSamples, lastSeenUs, out _, ref sampleCount, IntPtr.Zero);
        if (rcCount != NvmlSuccess || sampleCount == 0)
        {
            return false;
        }

        int allocCount = (int)Math.Min(sampleCount, 256U);
        int structSize = Marshal.SizeOf<NvmlSample>();
        IntPtr buffer = Marshal.AllocHGlobal(allocCount * structSize);
        try
        {
            uint requested = (uint)allocCount;
            int rcData = _nvmlDeviceGetSamples(devHandle, NvmlTotalPowerSamples, lastSeenUs, out int valType, ref requested, buffer);
            if (rcData != NvmlSuccess || requested == 0)
            {
                return false;
            }

            int actualCount = (int)Math.Min(requested, (uint)allocCount);
            var parsed = new List<(ulong TimestampUs, double Watts)>(actualCount);
            for (int i = 0; i < actualCount; i++)
            {
                var sample = Marshal.PtrToStructure<NvmlSample>(IntPtr.Add(buffer, i * structSize));
                if (TryExtractPowerWattsFromSample(sample, valType, out double sampleWatts))
                {
                    parsed.Add((sample.TimeStamp, sampleWatts));
                }
            }

            ulong nowUnixUs = (ulong)Math.Max(0L, now.ToUnixTimeMilliseconds()) * 1000UL;
            if (TrySelectFreshValidPowerSample(parsed, nowUnixUs, pIdle, pLimit, out watts, out ulong newestTs))
            {
                _lastPowerSampleTimestampUs[devHandle] = newestTs;
                return true;
            }

            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool TryExtractPowerWattsFromSample(NvmlSample sample, int valType, out double watts)
    {
        watts = 0.0;
        double mw = valType switch
        {
            NvmlValueTypeDouble => sample.DoubleValue,
            NvmlValueTypeUnsignedInt => sample.UIntValue,
            NvmlValueTypeUnsignedLong => sample.ULongValue,
            NvmlValueTypeUnsignedLongLong => sample.ULongLongValue,
            NvmlValueTypeSignedLongLong => sample.LongLongValue,
            _ => double.NaN
        };

        if (!double.IsFinite(mw) || mw <= 0.0)
        {
            return false;
        }

        watts = mw / 1000.0;
        return double.IsFinite(watts) && watts > 0.0;
    }

    private static T? GetOptionalDelegate<T>(IntPtr module, string exportName) where T : Delegate
    {
        return NativeLibrary.TryGetExport(module, exportName, out IntPtr addr)
            ? Marshal.GetDelegateForFunctionPointer<T>(addr)
            : null;
    }

    private string ReadNvmlName(IntPtr devHandle)
    {
        if (_nvmlDeviceGetName is null)
        {
            return string.Empty;
        }

        byte[] buf = new byte[96];
        if (_nvmlDeviceGetName(devHandle, buf, (uint)buf.Length) == NvmlSuccess)
        {
            int zero = Array.IndexOf(buf, (byte)0);
            int len = zero >= 0 ? zero : buf.Length;
            return Encoding.ASCII.GetString(buf, 0, len).Trim();
        }

        return string.Empty;
    }

    private uint ReadNvmlPciDeviceId(IntPtr devHandle)
    {
        if (_nvmlDeviceGetPciInfoV3 is null)
        {
            return 0;
        }

        if (_nvmlDeviceGetPciInfoV3(devHandle, out NvmlPciInfo pci) == NvmlSuccess)
        {
            // Upper 16 bits of pciDeviceId are PCI Device ID; lower 16 bits are PCI Vendor ID.
            return (pci.PciDeviceId >> 16) & 0xFFFF;
        }

        return 0;
    }

    private static (uint Index, IntPtr Handle, string Name, uint PciDeviceId) MatchNvmlHandle(
        GpuAdapterInfo adapter,
        List<(uint Index, IntPtr Handle, string Name, uint PciDeviceId)> handles)
    {
        foreach (var h in handles)
        {
            if (h.PciDeviceId != 0 && h.PciDeviceId == adapter.DeviceId)
            {
                return h;
            }
        }

        foreach (var h in handles)
        {
            if (!string.IsNullOrWhiteSpace(h.Name) &&
                (adapter.Name.Contains(h.Name, StringComparison.OrdinalIgnoreCase) ||
                 h.Name.Contains(adapter.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return h;
            }
        }

        return handles.Count == 1 ? handles[0] : default;
    }

    private static bool IsTdrError(int rc) => rc == NvmlErrorGpuIsLost || rc == NvmlErrorResetRequired;

    private void TriggerTdrBackoff(DateTimeOffset now)
    {
        ShutdownNvmlInternal();
        _tdrFailureCount = Math.Min(_tdrFailureCount + 1, 5);
        int delaySeconds = Math.Min(30, 1 << _tdrFailureCount); // 2, 4, 8, 16, 30s
        _tdrBackoffUntilUtc = now.AddSeconds(delaySeconds);
    }

    private void ShutdownNvmlInternal()
    {
        if (_nvmlInitialized && _nvmlShutdown is not null)
        {
            try
            {
                _nvmlShutdown();
            }
            catch
            {
                // Ignore native shutdown errors during TDR cleanup.
            }
        }
        _nvmlInitialized = false;
        _lastPowerSampleTimestampUs.Clear();
    }

    private TelemetrySample BuildDisconnectedSample(GpuAdapterInfo adapter, DateTimeOffset now, long ticks, string detail)
    {
        string deviceId = BuildDeviceId(adapter);
        return new TelemetrySample
        {
            DeviceId = deviceId,
            ComponentId = deviceId,
            SensorId = $"{deviceId}:nvml:board_power",
            SensorName = $"{adapter.Name} (GPU Board)",
            Provider = Name,
            Category = ComponentCategory.GpuBoard,
            TimestampUtc = now,
            MonotonicTicks = ticks,
            PowerWatts = null,
            MeasurementScope = MeasurementScope.GpuBoard,
            MeasurementType = MeasurementType.Unavailable,
            Confidence = ConfidenceInfo.None("GPU lost / TDR reset in progress"),
            SampleAge = TimeSpan.Zero,
            Status = SensorStatus.Disconnected,
            DiagnosticDetail = detail
        };
    }

    private TelemetrySample BuildFallbackEngineOnlySample(
        GpuAdapterInfo adapter,
        double? engineUtilPercent,
        DateTimeOffset now,
        long ticks,
        string reason)
    {
        string deviceId = BuildDeviceId(adapter);
        var extra = engineUtilPercent.HasValue
            ? new Dictionary<string, double> { ["gpu_utilization_pct"] = engineUtilPercent.Value }
            : null;

        return new TelemetrySample
        {
            DeviceId = deviceId,
            ComponentId = deviceId,
            SensorId = $"{deviceId}:nvml:board_power",
            SensorName = $"{adapter.Name} (GPU Board)",
            Provider = Name,
            Category = ComponentCategory.GpuBoard,
            TimestampUtc = now,
            MonotonicTicks = ticks,
            PowerWatts = null,
            MeasurementScope = MeasurementScope.GpuBoard,
            MeasurementType = MeasurementType.Unavailable,
            Confidence = ConfidenceInfo.None(reason),
            SampleAge = TimeSpan.Zero,
            Status = SensorStatus.Unsupported,
            DiagnosticDetail = reason,
            ExtraMetrics = extra
        };
    }

    private static string BuildDeviceId(GpuAdapterInfo adapter) =>
        $"gpu:nvidia:{adapter.DeviceId:X4}:{adapter.Luid:X16}";

    public void Dispose()
    {
        lock (_sync)
        {
            ShutdownNvmlInternal();
            if (_nvmlHandle != IntPtr.Zero)
            {
                NativeLibrary.Free(_nvmlHandle);
                _nvmlHandle = IntPtr.Zero;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlPciInfo
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] BusIdLegacy;
        public uint Domain;
        public uint Bus;
        public uint Device;
        public uint PciDeviceId;
        public uint PciSubSystemId;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] BusId;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlInitV2Delegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlShutdownDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetCountV2Delegate(out uint deviceCount);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetHandleByIndexV2Delegate(uint index, out IntPtr device);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetNameDelegate(IntPtr device, [Out] byte[] name, uint length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPowerUsageDelegate(IntPtr device, out uint powerMw);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetEnforcedPowerLimitDelegate(IntPtr device, out uint limitMw);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPowerManagementLimitDelegate(IntPtr device, out uint limitMw);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetUtilizationRatesDelegate(IntPtr device, out NvmlUtilization utilization);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetClockInfoDelegate(IntPtr device, int type, out uint clockMhz);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetMaxClockInfoDelegate(IntPtr device, int type, out uint clockMhz);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetTemperatureDelegate(IntPtr device, int sensorType, out uint tempC);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetFanSpeedDelegate(IntPtr device, out uint speedPercent);

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct NvmlSample
    {
        [FieldOffset(0)]
        public ulong TimeStamp;
        [FieldOffset(8)]
        public double DoubleValue;
        [FieldOffset(8)]
        public uint UIntValue;
        [FieldOffset(8)]
        public uint ULongValue;
        [FieldOffset(8)]
        public ulong ULongLongValue;
        [FieldOffset(8)]
        public long LongLongValue;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPciInfoV3Delegate(IntPtr device, out NvmlPciInfo pci);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetSamplesDelegate(
        IntPtr device,
        int type,
        ulong lastSeenTimeStamp,
        out int sampleValType,
        ref uint sampleCount,
        IntPtr samples);
}
