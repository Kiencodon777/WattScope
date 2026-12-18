using WattScope.Core.Enums;

namespace WattScope.EnergyEngine;

public static class SamplingPolicyHelper
{
    public static TimeSpan GetInterval(SamplingPolicy policy, bool isSystemIdle = false) => policy switch
    {
        SamplingPolicy.Ms500 => TimeSpan.FromMilliseconds(500),
        SamplingPolicy.Sec1 => TimeSpan.FromSeconds(1),
        SamplingPolicy.Sec2 => TimeSpan.FromSeconds(2),
        SamplingPolicy.Sec5 => TimeSpan.FromSeconds(5),
        SamplingPolicy.Adaptive => isSystemIdle ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(1),
        SamplingPolicy.LowPower => TimeSpan.FromSeconds(5),
        _ => TimeSpan.FromSeconds(1)
    };

    public static double GetMaxGapSeconds(SamplingPolicy policy, bool isSystemIdle = false)
    {
        var intervalSec = GetInterval(policy, isSystemIdle).TotalSeconds;
        return Math.Max(15.0, 3.0 * intervalSec);
    }
}
