using WattScope.Core.Enums;
using WattScope.Core.Models;

namespace WattScope.Telemetry;

public sealed record TopologyDiffResult(
    bool HasTopologyChange,
    IReadOnlyList<string> AddedDeviceIds,
    IReadOnlyList<string> RemovedDeviceIds,
    IReadOnlyDictionary<string, int> ConsecutiveProviderFaults);

/// <summary>
/// Tracks active device/component topology across polling cycles and records consecutive
/// provider faults / disconnections so hot-plug or TDR resets can be surfaced cleanly.
/// </summary>
public sealed class TopologyAndFaultTracker
{
    private readonly object _sync = new();
    private HashSet<string> _knownDeviceIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _providerFaultStreaks = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasBaseline;

    public TopologyDiffResult Update(IReadOnlyList<TelemetrySample> normalizedSamples)
    {
        lock (_sync)
        {
            var currentDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var providerSawHealthy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var providerSawFault = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var sample in normalizedSamples)
            {
                if (!string.IsNullOrWhiteSpace(sample.DeviceId))
                {
                    currentDevices.Add(sample.DeviceId);
                }

                if (sample.Status is SensorStatus.Faulted or SensorStatus.Disconnected)
                {
                    providerSawFault.Add(sample.Provider);
                }
                else if (sample.Status is SensorStatus.Ok or SensorStatus.Sleeping or SensorStatus.Unsupported or SensorStatus.RequiresAdmin)
                {
                    providerSawHealthy.Add(sample.Provider);
                }
            }

            foreach (var provider in providerSawHealthy)
            {
                _providerFaultStreaks[provider] = 0;
            }

            foreach (var provider in providerSawFault)
            {
                if (!providerSawHealthy.Contains(provider))
                {
                    _providerFaultStreaks[provider] = _providerFaultStreaks.TryGetValue(provider, out int prev)
                        ? prev + 1
                        : 1;
                }
            }

            if (!_hasBaseline)
            {
                _knownDeviceIds = currentDevices;
                _hasBaseline = true;
                return new TopologyDiffResult(
                    HasTopologyChange: false,
                    AddedDeviceIds: Array.Empty<string>(),
                    RemovedDeviceIds: Array.Empty<string>(),
                    ConsecutiveProviderFaults: new Dictionary<string, int>(_providerFaultStreaks, StringComparer.OrdinalIgnoreCase));
            }

            var added = currentDevices.Except(_knownDeviceIds, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
            var removed = _knownDeviceIds.Except(currentDevices, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
            bool changed = added.Count > 0 || removed.Count > 0;

            _knownDeviceIds = currentDevices;

            return new TopologyDiffResult(
                changed,
                added,
                removed,
                new Dictionary<string, int>(_providerFaultStreaks, StringComparer.OrdinalIgnoreCase));
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _knownDeviceIds.Clear();
            _providerFaultStreaks.Clear();
            _hasBaseline = false;
        }
    }
}
