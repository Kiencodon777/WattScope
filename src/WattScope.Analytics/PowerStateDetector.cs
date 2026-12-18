using WattScope.Core.Enums;
using WattScope.Core.Models;

namespace WattScope.Analytics;

public sealed class PowerStateDetector
{
    private readonly Queue<PowerStateKind> _history = new();
    private readonly int _hysteresisSamples;
    private PowerStateKind _currentState = PowerStateKind.Unknown;

    public PowerStateKind CurrentState => _currentState;

    public PowerStateDetector(int hysteresisSamples = 3)
    {
        _hysteresisSamples = Math.Max(1, hysteresisSamples);
    }

    public PowerStateKind Update(PowerBreakdown breakdown, AppAttributionResult? appAttribution = null)
    {
        var candidate = ClassifyInstant(breakdown, appAttribution);
        _history.Enqueue(candidate);
        while (_history.Count > _hysteresisSamples)
        {
            _history.Dequeue();
        }

        if (_currentState == PowerStateKind.Unknown || _history.All(s => s == candidate))
        {
            _currentState = candidate;
        }

        return _currentState;
    }

    public static PowerStateKind ClassifyInstant(PowerBreakdown breakdown, AppAttributionResult? appAttribution = null)
    {
        if (breakdown.PPcAcWatts <= 0.0 && breakdown.PDcWatts <= 0.0)
        {
            return PowerStateKind.Unknown;
        }

        if (breakdown.PPcAcWatts < 8.0)
        {
            return PowerStateKind.SleepOrStandby;
        }

        double cpuPower = 0;
        double gpuPower = 0;
        double? cpuUtil = null;
        double? gpuUtil = null;

        foreach (var s in breakdown.ComponentSamples)
        {
            if (s.Category == ComponentCategory.CpuPackage && s.PowerWatts is double cw)
            {
                cpuPower = Math.Max(cpuPower, cw);
            }
            else if (s.Category == ComponentCategory.GpuBoard && s.PowerWatts is double gw)
            {
                gpuPower = Math.Max(gpuPower, gw);
            }

            if (s.ExtraMetrics is not null)
            {
                if (s.ExtraMetrics.TryGetValue("utilization_percent", out var u))
                {
                    if (s.Category is ComponentCategory.CpuPackage or ComponentCategory.CpuCore)
                    {
                        cpuUtil = Math.Max(cpuUtil ?? 0, u);
                    }
                    else if (s.Category is ComponentCategory.GpuBoard or ComponentCategory.GpuCore)
                    {
                        gpuUtil = Math.Max(gpuUtil ?? 0, u);
                    }
                }
            }
        }

        if (appAttribution is not null && appAttribution.Apps.Count > 0)
        {
            var totalAppCpu = appAttribution.Apps.Sum(a => a.CpuPercent);
            var maxAppGpu = appAttribution.Apps.Max(a => a.GpuPercent);
            cpuUtil ??= totalAppCpu;
            gpuUtil ??= maxAppGpu;
        }

        var effGpuUtil = gpuUtil ?? 0.0;
        var effCpuUtil = cpuUtil ?? 0.0;

        // High GPU load + active CPU -> Gaming / 3D or GPU Render
        if (gpuPower >= 45.0 || effGpuUtil >= 55.0)
        {
            if (effCpuUtil >= 75.0 || cpuPower >= 65.0)
            {
                return PowerStateKind.RenderingOrCompute;
            }
            return PowerStateKind.GamingOr3D;
        }

        // High CPU load without heavy 3D GPU load -> Compute / Render / Compile
        if (cpuPower >= 50.0 || effCpuUtil >= 60.0)
        {
            return PowerStateKind.RenderingOrCompute;
        }

        // Light / Work
        if (breakdown.PPcAcWatts >= 35.0 || effCpuUtil >= 12.0 || effGpuUtil >= 12.0)
        {
            return PowerStateKind.BrowsingOrOffice;
        }

        return PowerStateKind.Idle;
    }
}
