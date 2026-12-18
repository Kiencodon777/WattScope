using System.Collections.Concurrent;
using System.Diagnostics;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Hardware;

/// <summary>
/// Reads Windows native "Energy Meter" (Intel/AMD RAPL domains via Windows EMI) and
/// "Power Meter" (ACPI Power Meter Interface) performance counters.
/// Works without Administrator elevation and is immune to HVCI/Secure Boot restrictions.
/// </summary>
public sealed class WindowsEnergyMeterProvider : IHardwareSensorProvider, IDisposable
{
    private readonly ConcurrentDictionary<string, EnergyCounterHandle> _energyCounters = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PowerMeterHandle> _powerCounters = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();
    private bool _initialized;
    private bool _energyCategoryExists;
    private bool _powerCategoryExists;

    public string Name => "WindowsEnergyMeter";
    public int Priority => 100;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RefreshCounters();
        _initialized = true;
        return Task.CompletedTask;
    }

    public Task HandleTopologyChangeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RefreshCounters();
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<SensorCapabilityEntry>> DiscoverCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        if (!_initialized)
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
        }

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
                s.DiagnosticDetail ?? "Windows Energy/Power Meter counter"));
        }

        if (entries.Count == 0)
        {
            entries.Add(new SensorCapabilityEntry(
                Name,
                "windows-emi",
                "Windows Energy Meter",
                ComponentCategory.CpuPackage,
                MeasurementScope.CpuPackage,
                SensorAvailability.Unsupported,
                "Windows 'Energy Meter' and 'Power Meter' counter instances not exposed on this hardware/OS"));
        }

        return entries;
    }

    public Task<IReadOnlyList<TelemetrySample>> PollAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_initialized)
        {
            RefreshCounters();
            _initialized = true;
        }

        var now = DateTimeOffset.UtcNow;
        var ticks = Stopwatch.GetTimestamp();
        var samples = new List<TelemetrySample>();

        foreach (var kvp in _energyCounters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var handle = kvp.Value;

            if (string.Equals(handle.InstanceName, "_Total", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                // Windows Energy Meter "\Power" reports milliwatts (mW).
                // Windows Energy Meter "\Energy" reports picowatt-hours (pWh = 1e-12 Wh).
                double rawPowerMw = handle.PowerCounter.NextValue();
                double rawEnergyPwh = handle.EnergyCounter is not null ? handle.EnergyCounter.NextValue() : 0.0;

                double watts = rawPowerMw / 1000.0;
                double energyWh = rawEnergyPwh * 1e-12;

                // On CPUs where PP1 (iGPU) or DRAM RAPL domain is unsupported (e.g. F-series desktop CPUs),
                // Windows reports constant 0 mW and 0 pWh. Mark Unsupported instead of falsely reporting 0 W.
                bool domainInactiveOrUnsupported = rawPowerMw <= 0.0 && rawEnergyPwh <= 0.0;
                var (category, scope, friendlyName) = MapEnergyDomain(handle.InstanceName);

                if (domainInactiveOrUnsupported)
                {
                    samples.Add(new TelemetrySample
                    {
                        DeviceId = $"emi:{handle.PackageKey}",
                        ComponentId = $"cpu:{handle.PackageKey}",
                        SensorId = $"emi:{handle.InstanceName}:power",
                        SensorName = friendlyName,
                        Provider = Name,
                        Category = category,
                        TimestampUtc = now,
                        MonotonicTicks = ticks,
                        PowerWatts = null,
                        CumulativeEnergyWh = null,
                        MeasurementScope = scope,
                        MeasurementType = MeasurementType.Unavailable,
                        Confidence = ConfidenceInfo.None("RAPL domain counter is 0 mW and 0 pWh (domain unsupported or fused off on this CPU)"),
                        SampleAge = TimeSpan.Zero,
                        Status = SensorStatus.Unsupported,
                        DiagnosticDetail = $"Energy Meter instance '{handle.InstanceName}' returned 0 mW / 0 pWh (inactive or unsupported RAPL domain)"
                    });
                    continue;
                }

                samples.Add(new TelemetrySample
                {
                    DeviceId = $"emi:{handle.PackageKey}",
                    ComponentId = $"cpu:{handle.PackageKey}",
                    SensorId = $"emi:{handle.InstanceName}:power",
                    SensorName = friendlyName,
                    Provider = Name,
                    Category = category,
                    TimestampUtc = now,
                    MonotonicTicks = ticks,
                    PowerWatts = watts,
                    CumulativeEnergyWh = energyWh > 0 ? energyWh : null,
                    MeasurementScope = scope,
                    MeasurementType = MeasurementType.HardwareReported,
                    Confidence = ConfidenceInfo.High(4.0, "Windows Energy Meter (RAPL silicon telemetry, non-Admin)"),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.Ok,
                    DiagnosticDetail = category == ComponentCategory.CpuCore || category == ComponentCategory.CpuIGpu
                        ? $"Sub-domain of {handle.PackageKey}_PKG (excluded when CpuPackage is active)"
                        : "Windows Energy Meter RAPL hardware counter"
                });
            }
            catch (Exception ex)
            {
                var (category, scope, friendlyName) = MapEnergyDomain(handle.InstanceName);
                samples.Add(new TelemetrySample
                {
                    DeviceId = $"emi:{handle.PackageKey}",
                    ComponentId = $"cpu:{handle.PackageKey}",
                    SensorId = $"emi:{handle.InstanceName}:power",
                    SensorName = friendlyName,
                    Provider = Name,
                    Category = category,
                    TimestampUtc = now,
                    MonotonicTicks = ticks,
                    PowerWatts = null,
                    MeasurementScope = scope,
                    MeasurementType = MeasurementType.Unavailable,
                    Confidence = ConfidenceInfo.None(ex.Message),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.Faulted,
                    DiagnosticDetail = $"Failed reading Energy Meter '{handle.InstanceName}': {ex.Message}"
                });
            }
        }

        foreach (var kvp in _powerCounters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var handle = kvp.Value;
            try
            {
                double rawMw = handle.PowerCounter.NextValue();
                double watts = rawMw / 1000.0;
                double? budgetWatts = null;
                if (handle.BudgetCounter is not null)
                {
                    double rawBudget = handle.BudgetCounter.NextValue();
                    if (rawBudget > 0)
                    {
                        budgetWatts = rawBudget / 1000.0;
                    }
                }

                if (watts <= 0.0 && !budgetWatts.HasValue)
                {
                    continue;
                }

                var extra = new Dictionary<string, double>();
                if (budgetWatts.HasValue)
                {
                    extra["power_budget_watts"] = budgetWatts.Value;
                }

                samples.Add(new TelemetrySample
                {
                    DeviceId = $"acpi-pmi:{handle.InstanceName}",
                    ComponentId = $"system:{handle.InstanceName}",
                    SensorId = $"pmi:{handle.InstanceName}:power",
                    SensorName = $"ACPI Power Meter ({handle.InstanceName})",
                    Provider = Name,
                    Category = ComponentCategory.SystemTotal,
                    TimestampUtc = now,
                    MonotonicTicks = ticks,
                    PowerWatts = watts > 0.0 ? watts : null,
                    MeasurementScope = MeasurementScope.SystemDc,
                    MeasurementType = watts > 0.0 ? MeasurementType.HardwareReported : MeasurementType.Unavailable,
                    Confidence = watts > 0.0
                        ? ConfidenceInfo.High(5.0, "Windows ACPI Power Meter Interface")
                        : ConfidenceInfo.None("ACPI Power Meter returned <= 0 W"),
                    SampleAge = TimeSpan.Zero,
                    Status = watts > 0.0 ? SensorStatus.Ok : SensorStatus.Unsupported,
                    DiagnosticDetail = "Windows ACPI Power Meter counter",
                    ExtraMetrics = extra.Count > 0 ? extra : null
                });
            }
            catch (Exception ex)
            {
                samples.Add(new TelemetrySample
                {
                    DeviceId = $"acpi-pmi:{handle.InstanceName}",
                    ComponentId = $"system:{handle.InstanceName}",
                    SensorId = $"pmi:{handle.InstanceName}:power",
                    SensorName = $"ACPI Power Meter ({handle.InstanceName})",
                    Provider = Name,
                    Category = ComponentCategory.SystemTotal,
                    TimestampUtc = now,
                    MonotonicTicks = ticks,
                    PowerWatts = null,
                    MeasurementScope = MeasurementScope.SystemDc,
                    MeasurementType = MeasurementType.Unavailable,
                    Confidence = ConfidenceInfo.None(ex.Message),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.Faulted,
                    DiagnosticDetail = $"ACPI Power Meter read failed: {ex.Message}"
                });
            }
        }

        return Task.FromResult<IReadOnlyList<TelemetrySample>>(samples);
    }

    private void RefreshCounters()
    {
        lock (_sync)
        {
            DisposeCounters();

            try
            {
                _energyCategoryExists = PerformanceCounterCategory.Exists("Energy Meter");
                if (_energyCategoryExists)
                {
                    var cat = new PerformanceCounterCategory("Energy Meter");
                    foreach (string instance in cat.GetInstanceNames())
                    {
                        if (string.Equals(instance, "_Total", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var powerCounter = new PerformanceCounter("Energy Meter", "Power", instance, readOnly: true);
                        PerformanceCounter? energyCounter = null;
                        try
                        {
                            energyCounter = new PerformanceCounter("Energy Meter", "Energy", instance, readOnly: true);
                            _ = energyCounter.NextValue();
                        }
                        catch
                        {
                            energyCounter?.Dispose();
                            energyCounter = null;
                        }

                        // Prime initial sample
                        _ = powerCounter.NextValue();
                        _energyCounters[instance] = new EnergyCounterHandle(
                            instance,
                            ExtractPackageKey(instance),
                            powerCounter,
                            energyCounter);
                    }
                }
            }
            catch
            {
                _energyCategoryExists = false;
            }

            try
            {
                _powerCategoryExists = PerformanceCounterCategory.Exists("Power Meter");
                if (_powerCategoryExists)
                {
                    var cat = new PerformanceCounterCategory("Power Meter");
                    foreach (string instance in cat.GetInstanceNames())
                    {
                        var powerCounter = new PerformanceCounter("Power Meter", "Power", instance, readOnly: true);
                        PerformanceCounter? budgetCounter = null;
                        try
                        {
                            budgetCounter = new PerformanceCounter("Power Meter", "Power Budget", instance, readOnly: true);
                            _ = budgetCounter.NextValue();
                        }
                        catch
                        {
                            budgetCounter?.Dispose();
                            budgetCounter = null;
                        }

                        _ = powerCounter.NextValue();
                        _powerCounters[instance] = new PowerMeterHandle(instance, powerCounter, budgetCounter);
                    }
                }
            }
            catch
            {
                _powerCategoryExists = false;
            }
        }
    }

    private static string ExtractPackageKey(string instanceName)
    {
        int idx = instanceName.LastIndexOf('_');
        return idx > 0 ? instanceName[..idx] : instanceName;
    }

    private static (ComponentCategory Category, MeasurementScope Scope, string FriendlyName) MapEnergyDomain(string instanceName)
    {
        if (instanceName.EndsWith("_PKG", StringComparison.OrdinalIgnoreCase))
        {
            return (ComponentCategory.CpuPackage, MeasurementScope.CpuPackage, $"CPU Package ({instanceName})");
        }
        if (instanceName.EndsWith("_PP0", StringComparison.OrdinalIgnoreCase))
        {
            return (ComponentCategory.CpuCore, MeasurementScope.CpuCore, $"CPU Cores PP0 ({instanceName})");
        }
        if (instanceName.EndsWith("_PP1", StringComparison.OrdinalIgnoreCase))
        {
            return (ComponentCategory.CpuIGpu, MeasurementScope.CpuUncore, $"CPU iGPU/Uncore PP1 ({instanceName})");
        }
        if (instanceName.EndsWith("_DRAM", StringComparison.OrdinalIgnoreCase))
        {
            return (ComponentCategory.CpuDram, MeasurementScope.CpuDram, $"CPU DRAM RAPL ({instanceName})");
        }

        return (ComponentCategory.CpuPackage, MeasurementScope.Component, $"Energy Meter ({instanceName})");
    }

    private void DisposeCounters()
    {
        foreach (var h in _energyCounters.Values)
        {
            h.Dispose();
        }
        _energyCounters.Clear();

        foreach (var h in _powerCounters.Values)
        {
            h.Dispose();
        }
        _powerCounters.Clear();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            DisposeCounters();
        }
    }

    private sealed record EnergyCounterHandle(
        string InstanceName,
        string PackageKey,
        PerformanceCounter PowerCounter,
        PerformanceCounter? EnergyCounter) : IDisposable
    {
        public void Dispose()
        {
            PowerCounter.Dispose();
            EnergyCounter?.Dispose();
        }
    }

    private sealed record PowerMeterHandle(
        string InstanceName,
        PerformanceCounter PowerCounter,
        PerformanceCounter? BudgetCounter) : IDisposable
    {
        public void Dispose()
        {
            PowerCounter.Dispose();
            BudgetCounter?.Dispose();
        }
    }
}
