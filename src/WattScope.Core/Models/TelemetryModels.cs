using WattScope.Core.Enums;

namespace WattScope.Core.Models;

public sealed record ConfidenceInfo(
    double Score,
    ConfidenceLevel Level,
    double ErrorMarginPercent,
    string Assumptions)
{
    public static ConfidenceInfo None(string reason) =>
        new(0.0, ConfidenceLevel.None, 100.0, reason);

    public static ConfidenceInfo High(double errorMarginPercent = 3.0, string assumptions = "Direct hardware telemetry") =>
        new(0.95, ConfidenceLevel.High, errorMarginPercent, assumptions);

    public static ConfidenceInfo Medium(double errorMarginPercent = 20.0, string assumptions = "Bounded estimation model") =>
        new(0.70, ConfidenceLevel.Medium, errorMarginPercent, assumptions);

    public static ConfidenceInfo Low(double errorMarginPercent = 35.0, string assumptions = "Fallback heuristic model") =>
        new(0.45, ConfidenceLevel.Low, errorMarginPercent, assumptions);
}

public sealed record TelemetrySample
{
    public required string DeviceId { get; init; }
    public required string ComponentId { get; init; }
    public required string SensorId { get; init; }
    public required string SensorName { get; init; }
    public required string Provider { get; init; }
    public ComponentCategory Category { get; init; }
    public DateTimeOffset TimestampUtc { get; init; }
    public long MonotonicTicks { get; init; }
    public double? PowerWatts { get; init; }
    public double? ApparentPowerVa { get; init; }
    public double? PowerFactor { get; init; }
    public double? VoltageVolts { get; init; }
    public double? CurrentAmps { get; init; }
    public double? CumulativeEnergyWh { get; init; }
    public MeasurementScope MeasurementScope { get; init; }
    public MeasurementType MeasurementType { get; init; }
    public required ConfidenceInfo Confidence { get; init; }
    public TimeSpan SampleAge { get; init; }
    public SensorStatus Status { get; init; }
    public string CalibrationVersion { get; init; } = "uncalibrated-v1";
    public string? DiagnosticDetail { get; init; }
    public IReadOnlyDictionary<string, double>? ExtraMetrics { get; init; }
}

public sealed record SensorCapabilityEntry(
    string ProviderName,
    string DeviceId,
    string ComponentName,
    ComponentCategory Category,
    MeasurementScope Scope,
    SensorAvailability Availability,
    string DiagnosticDetail);

public sealed record NormalizationResult(
    IReadOnlyList<TelemetrySample> Samples,
    IReadOnlyList<SensorCapabilityEntry> Capabilities);

public sealed record PowerBreakdown
{
    public DateTimeOffset TimestampUtc { get; init; }
    public long MonotonicTicks { get; init; }
    public double PDcWatts { get; init; }
    public double PPcAcWatts { get; init; }
    public double PPsuLossWatts { get; init; }
    public double PMonitorsWatts { get; init; }
    public double PExternalWatts { get; init; }
    public double PTotalWatts { get; init; }
    public double PsuEfficiency { get; init; }
    public double PsuLoadFraction { get; init; }
    public OperatingMode OperatingMode { get; init; }
    public IReadOnlyList<string> DeduplicationNotes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ExcludedSensorIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<TelemetrySample> ComponentSamples { get; init; } = Array.Empty<TelemetrySample>();
    public MeasurementType OverallMeasurementType { get; init; }
    public required ConfidenceInfo OverallConfidence { get; init; }
}

public sealed record ComponentPowerSummary(double CpuWatts, double GpuWatts, double OtherDcWatts);

public static class PowerBreakdownExtensions
{
    public static ComponentPowerSummary SummarizeDcComponents(this PowerBreakdown breakdown)
    {
        ArgumentNullException.ThrowIfNull(breakdown);

        var excluded = new HashSet<string>(breakdown.ExcludedSensorIds, StringComparer.OrdinalIgnoreCase);
        double cpuWatts = 0.0;
        double gpuWatts = 0.0;

        foreach (var sample in breakdown.ComponentSamples)
        {
            if (excluded.Contains(sample.SensorId))
            {
                continue;
            }

            if (sample.PowerWatts is not double watts || !double.IsFinite(watts) || watts < 0.0)
            {
                continue;
            }

            if (sample.MeasurementType == MeasurementType.Unavailable)
            {
                continue;
            }

            if (sample.Status is not (SensorStatus.Ok or SensorStatus.Sleeping))
            {
                continue;
            }

            if (sample.Category is ComponentCategory.CpuPackage
                or ComponentCategory.CpuCore
                or ComponentCategory.CpuUncore
                or ComponentCategory.CpuIGpu)
            {
                cpuWatts += watts;
            }
            else if (sample.Category is ComponentCategory.GpuBoard
                or ComponentCategory.GpuCore
                or ComponentCategory.GpuVram)
            {
                gpuWatts += watts;
            }
        }

        var pDc = double.IsFinite(breakdown.PDcWatts) && breakdown.PDcWatts > 0.0 ? breakdown.PDcWatts : 0.0;
        var otherDcWatts = Math.Max(0.0, pDc - cpuWatts - gpuWatts);
        return new ComponentPowerSummary(cpuWatts, gpuWatts, otherDcWatts);
    }
}
