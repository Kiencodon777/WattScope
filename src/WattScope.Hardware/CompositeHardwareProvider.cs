using System.Diagnostics;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Hardware;

/// <summary>
/// Orchestrates all hardware sensor providers ordered by Priority descending.
/// Isolates per-provider faults so a failing/blocked provider never crashes polling,
/// and propagates WM_DEVICECHANGE / periodic topology refresh across all providers.
/// </summary>
public sealed class CompositeHardwareProvider : IHardwareSensorProvider, IDisposable
{
    private readonly IReadOnlyList<IHardwareSensorProvider> _providers;

    public CompositeHardwareProvider()
        : this(
        [
            new WindowsEnergyMeterProvider(),
            new NvmlGpuProvider(),
            new AdlxGpuProvider(),
            new IntelGpuProvider(),
            new DdcCiMonitorProvider(),
            new LibreHardwareMonitorProvider(),
            new WmiInventoryProvider()
        ])
    {
    }

    public CompositeHardwareProvider(IEnumerable<IHardwareSensorProvider> providers)
    {
        _providers = providers
            .OrderByDescending(p => p.Priority)
            .ToList();
    }

    public string Name => "CompositeHardwareProvider";
    public int Priority => 1000;

    public IReadOnlyList<IHardwareSensorProvider> Providers => _providers;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        foreach (var provider in _providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await provider.InitializeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Faulted provider initialization is isolated; PollAsync/DiscoverCapabilitiesAsync reports health.
            }
        }
    }

    public async Task<IReadOnlyList<SensorCapabilityEntry>> DiscoverCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        var all = new List<SensorCapabilityEntry>();
        foreach (var provider in _providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var caps = await provider.DiscoverCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
                all.AddRange(caps);
            }
            catch (Exception ex)
            {
                all.Add(new SensorCapabilityEntry(
                    provider.Name,
                    $"{provider.Name}:init",
                    provider.Name,
                    ComponentCategory.Motherboard,
                    MeasurementScope.Component,
                    SensorAvailability.Error,
                    $"Capability discovery failed cleanly: {ex.Message}"));
            }
        }

        return all;
    }

    public async Task<IReadOnlyList<TelemetrySample>> PollAsync(CancellationToken cancellationToken = default)
    {
        var tasks = _providers.Select(p => PollProviderSafelyAsync(p, cancellationToken));
        var batches = await Task.WhenAll(tasks).ConfigureAwait(false);

        var combined = new List<TelemetrySample>(batches.Sum(b => b.Count));
        foreach (var batch in batches)
        {
            combined.AddRange(batch);
        }
        return combined;
    }

    public async Task HandleTopologyChangeAsync(CancellationToken cancellationToken = default)
    {
        foreach (var provider in _providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await provider.HandleTopologyChangeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Keep remaining providers refreshing on topology change.
            }
        }
    }

    private static async Task<IReadOnlyList<TelemetrySample>> PollProviderSafelyAsync(
        IHardwareSensorProvider provider,
        CancellationToken cancellationToken)
    {
        try
        {
            return await provider.PollAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return
            [
                new TelemetrySample
                {
                    DeviceId = $"provider:{provider.Name}",
                    ComponentId = $"provider:{provider.Name}",
                    SensorId = $"provider:{provider.Name}:fault",
                    SensorName = provider.Name,
                    Provider = provider.Name,
                    Category = ComponentCategory.Motherboard,
                    TimestampUtc = DateTimeOffset.UtcNow,
                    MonotonicTicks = Stopwatch.GetTimestamp(),
                    PowerWatts = null,
                    MeasurementScope = MeasurementScope.Component,
                    MeasurementType = MeasurementType.Unavailable,
                    Confidence = ConfidenceInfo.None(ex.Message),
                    SampleAge = TimeSpan.Zero,
                    Status = SensorStatus.Faulted,
                    DiagnosticDetail = $"Provider '{provider.Name}' threw during poll: {ex.Message}"
                }
            ];
        }
    }

    public void Dispose()
    {
        foreach (var provider in _providers)
        {
            if (provider is IDisposable disposable)
            {
                try
                {
                    disposable.Dispose();
                }
                catch
                {
                    // Ignore disposal errors
                }
            }
        }
    }
}
