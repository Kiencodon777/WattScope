using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Telemetry;

/// <summary>
/// Validates, normalizes, and stamps sample age / staleness / fault metadata on raw TelemetrySample batches,
/// and builds the Sensor Capability Matrix (IReadOnlyList&lt;SensorCapabilityEntry&gt;).
/// Never defaults broken/NaN/faulted sensors to 0 W and never promotes Estimated readings to HardwareReported.
/// </summary>
public sealed class TelemetryNormalizer : ITelemetryNormalizer
{
    public const double MinValidPowerWatts = 0.0;
    public const double MaxValidPowerWatts = 10_000.0;
    public static readonly TimeSpan MinimumStaleThreshold = TimeSpan.FromSeconds(5);

    public NormalizationResult Normalize(
        IReadOnlyList<TelemetrySample> raw,
        TimeSpan sampleInterval,
        DateTimeOffset nowUtc)
    {
        if (raw.Count == 0)
        {
            return new NormalizationResult(Array.Empty<TelemetrySample>(), Array.Empty<SensorCapabilityEntry>());
        }

        var effectiveInterval = sampleInterval > TimeSpan.Zero ? sampleInterval : TimeSpan.FromSeconds(1);
        var staleThreshold = TimeSpan.FromTicks(Math.Max(MinimumStaleThreshold.Ticks, effectiveInterval.Ticks * 3));

        var normalizedSamples = new List<TelemetrySample>(raw.Count);
        var capabilityMap = new Dictionary<CapabilityKey, SensorCapabilityEntry>();

        foreach (var sample in raw)
        {
            var normalized = NormalizeSingle(sample, staleThreshold, nowUtc);
            normalizedSamples.Add(normalized);

            var availability = MapAvailability(normalized.Status, normalized.MeasurementType);
            var capKey = new CapabilityKey(
                normalized.Provider,
                normalized.DeviceId,
                normalized.SensorName,
                normalized.Category,
                normalized.MeasurementScope);

            var entry = new SensorCapabilityEntry(
                normalized.Provider,
                normalized.DeviceId,
                normalized.SensorName,
                normalized.Category,
                normalized.MeasurementScope,
                availability,
                normalized.DiagnosticDetail ?? availability.ToString());

            capabilityMap[capKey] = entry;
        }

        return new NormalizationResult(normalizedSamples, capabilityMap.Values.ToList());
    }

    private static TelemetrySample NormalizeSingle(
        TelemetrySample sample,
        TimeSpan staleThreshold,
        DateTimeOffset nowUtc)
    {
        TimeSpan age = nowUtc >= sample.TimestampUtc
            ? nowUtc - sample.TimestampUtc
            : TimeSpan.Zero;

        double? powerWatts = sample.PowerWatts;
        double? va = SanitizeNonNegativeFinite(sample.ApparentPowerVa);
        double? pf = SanitizePowerFactor(sample.PowerFactor);
        double? volts = SanitizeNonNegativeFinite(sample.VoltageVolts);
        double? amps = SanitizeNonNegativeFinite(sample.CurrentAmps);
        double? energyWh = SanitizeNonNegativeFinite(sample.CumulativeEnergyWh);

        SensorStatus status = sample.Status;
        MeasurementType measurementType = sample.MeasurementType;
        ConfidenceInfo confidence = sample.Confidence;
        string? detail = sample.DiagnosticDetail;

        // 1. Validate numeric bounds on PowerWatts: NaN, Infinity, < 0 W, > 10,000 W -> Faulted, PowerWatts = null
        if (powerWatts.HasValue)
        {
            double w = powerWatts.Value;
            if (double.IsNaN(w) || double.IsInfinity(w) || w < MinValidPowerWatts || w > MaxValidPowerWatts)
            {
                string reason = $"PowerWatts out of valid bounds ({w} W; allowed [{MinValidPowerWatts}..{MaxValidPowerWatts}] W)";
                powerWatts = null;
                status = SensorStatus.Faulted;
                measurementType = MeasurementType.Unavailable;
                confidence = ConfidenceInfo.None(reason);
                detail = string.IsNullOrWhiteSpace(detail) ? reason : $"{detail}; {reason}";
            }
        }
        else if (status == SensorStatus.Ok &&
                 measurementType is MeasurementType.HardwareReported or MeasurementType.ExternalMeasured)
        {
            // An Ok hardware/external power sensor with null watts cannot be treated as valid reported power.
            status = SensorStatus.Faulted;
            measurementType = MeasurementType.Unavailable;
            confidence = ConfidenceInfo.None("Reported Ok power sensor had null PowerWatts");
            detail = string.IsNullOrWhiteSpace(detail) ? "Null PowerWatts on Ok power sensor" : $"{detail}; Null PowerWatts";
        }

        // 2. Check SampleAge staleness (> max(5s, 3 * sampleInterval))
        if (status == SensorStatus.Ok && age > staleThreshold)
        {
            status = SensorStatus.Stale;
            string staleNote = $"Sample age {age.TotalSeconds:F2}s exceeded staleness threshold {staleThreshold.TotalSeconds:F2}s";
            detail = string.IsNullOrWhiteSpace(detail) ? staleNote : $"{detail}; {staleNote}";
        }

        // 3. Preserve CalibrationVersion (never allow blank version)
        string calVersion = string.IsNullOrWhiteSpace(sample.CalibrationVersion)
            ? "uncalibrated-v1"
            : sample.CalibrationVersion;

        return sample with
        {
            PowerWatts = powerWatts,
            ApparentPowerVa = va,
            PowerFactor = pf,
            VoltageVolts = volts,
            CurrentAmps = amps,
            CumulativeEnergyWh = energyWh,
            SampleAge = age,
            Status = status,
            MeasurementType = measurementType,
            Confidence = confidence,
            CalibrationVersion = calVersion,
            DiagnosticDetail = detail
        };
    }

    private static double? SanitizeNonNegativeFinite(double? value)
    {
        if (!value.HasValue)
        {
            return null;
        }

        double v = value.Value;
        return double.IsNaN(v) || double.IsInfinity(v) || v < 0.0 ? null : v;
    }

    private static double? SanitizePowerFactor(double? value)
    {
        if (!value.HasValue)
        {
            return null;
        }

        double v = value.Value;
        if (double.IsNaN(v) || double.IsInfinity(v) || v < 0.0 || v > 1.0)
        {
            return null;
        }

        return v;
    }

    public static SensorAvailability MapAvailability(SensorStatus status, MeasurementType measurementType)
    {
        return status switch
        {
            SensorStatus.Ok when measurementType is MeasurementType.Estimated or MeasurementType.UserConfigured =>
                SensorAvailability.EstimatedOnly,
            SensorStatus.Ok when measurementType is MeasurementType.HardwareReported or MeasurementType.ExternalMeasured =>
                SensorAvailability.Available,
            SensorStatus.Ok => SensorAvailability.EstimatedOnly,
            SensorStatus.RequiresAdmin => SensorAvailability.RequiresAdmin,
            SensorStatus.Sleeping => SensorAvailability.Sleeping,
            SensorStatus.Unsupported => SensorAvailability.Unsupported,
            _ => SensorAvailability.Error
        };
    }

    private readonly record struct CapabilityKey(
        string ProviderName,
        string DeviceId,
        string ComponentName,
        ComponentCategory Category,
        MeasurementScope Scope);
}
