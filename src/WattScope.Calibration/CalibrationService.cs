using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Calibration;

public sealed record CalibrationServiceOptions
{
    public double PsuRatedWatts { get; init; } = 450.0;
    public string? PersistenceFilePath { get; init; }
}

/// <summary>
/// Hybrid workload residual calibration, PSU efficiency curve calibration from
/// external meter vs internal P_DC pairs, and monitor brightness calibration.
/// </summary>
public sealed class CalibrationService : ICalibrationService
{
    private static readonly string[] StandardWorkloads =
        ["Idle", "Light", "Work", "Gaming", "Render", "Custom"];

    private static readonly double[] PsuAnchorLoads =
        [0.05, 0.10, 0.20, 0.35, 0.50, 0.75, 1.00];

    private readonly CalibrationServiceOptions _options;
    private readonly List<MonitorBrightnessCalibrationProfile> _monitorProfiles = new();
    private CalibrationProfile _activeProfile;

    public CalibrationService(
        CalibrationServiceOptions? options = null,
        CalibrationProfile? initialProfile = null)
    {
        _options = options ?? new CalibrationServiceOptions();

        if (initialProfile is not null)
        {
            _activeProfile = initialProfile;
        }
        else if (!string.IsNullOrWhiteSpace(_options.PersistenceFilePath))
        {
            var loaded = CalibrationStorage.LoadBundle(_options.PersistenceFilePath);
            if (loaded is not null)
            {
                _activeProfile = loaded.PsuAndWorkloadProfile;
                _monitorProfiles.AddRange(loaded.MonitorProfiles);
            }
            else
            {
                _activeProfile = CreateDefaultProfile();
            }
        }
        else
        {
            _activeProfile = CreateDefaultProfile();
        }
    }

    public CalibrationSample ComputeCalibrationSample(
        PowerBreakdown estimatedBreakdown,
        double externalPcAcWatts,
        string workloadTag)
    {
        ArgumentNullException.ThrowIfNull(estimatedBreakdown);

        if (!double.IsFinite(externalPcAcWatts) || externalPcAcWatts <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(externalPcAcWatts), "External PC AC watts must be finite and > 0.");
        }

        var normalizedTag = NormalizeWorkloadTag(workloadTag);
        var pDc = Math.Max(0.0, double.IsFinite(estimatedBreakdown.PDcWatts) ? estimatedBreakdown.PDcWatts : 0.0);
        var estAc = Math.Max(0.0, double.IsFinite(estimatedBreakdown.PPcAcWatts) ? estimatedBreakdown.PPcAcWatts : 0.0);

        var eff = pDc > 0.0
            ? Math.Clamp(pDc / externalPcAcWatts, 0.30, 0.99)
            : Math.Clamp(estimatedBreakdown.PsuEfficiency, 0.30, 0.99);

        var residual = externalPcAcWatts - estAc;

        return new CalibrationSample(
            estimatedBreakdown.TimestampUtc == default ? DateTimeOffset.UtcNow : estimatedBreakdown.TimestampUtc,
            normalizedTag,
            Math.Round(pDc, 3),
            Math.Round(estAc, 3),
            Math.Round(externalPcAcWatts, 3),
            Math.Round(eff, 4),
            Math.Round(residual, 3));
    }

    public CalibrationProfile UpdateProfile(
        CalibrationProfile? current,
        IReadOnlyList<CalibrationSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);

        var baseProfile = current ?? _activeProfile;
        var validSamples = samples
            .Where(s => double.IsFinite(s.ExternalPPcAcWatts) && s.ExternalPPcAcWatts > 0.5 &&
                        double.IsFinite(s.EstimatedPPcAcWatts) && s.EstimatedPPcAcWatts > 0.5 &&
                        double.IsFinite(s.EffectivePsuEfficiency) && s.EffectivePsuEfficiency is >= 0.30 and <= 0.99)
            .ToList();

        if (validSamples.Count == 0)
        {
            return baseProfile;
        }

        var rated = _options.PsuRatedWatts > 10.0 ? _options.PsuRatedWatts : 450.0;
        var calibratedCurve = BuildCalibratedPsuCurve(validSamples, rated, baseProfile.CalibratedPsuCurve);

        var scaleFactors = new Dictionary<string, double>(baseProfile.WorkloadScaleFactors, StringComparer.OrdinalIgnoreCase);

        foreach (var group in validSamples.GroupBy(s => NormalizeWorkloadTag(s.WorkloadTag), StringComparer.OrdinalIgnoreCase))
        {
            var ratios = group
                .Select(s =>
                {
                    var postCurveAc = ComputePostCurvePredictedAc(s, calibratedCurve, rated);
                    return Math.Clamp(s.ExternalPPcAcWatts / postCurveAc, 0.50, 2.00);
                })
                .ToList();
            scaleFactors[group.Key] = Math.Round(Median(ratios), 4);
        }

        var allRatios = validSamples
            .Select(s =>
            {
                var postCurveAc = ComputePostCurvePredictedAc(s, calibratedCurve, rated);
                return Math.Clamp(s.ExternalPPcAcWatts / postCurveAc, 0.50, 2.00);
            })
            .ToList();
        scaleFactors["default"] = Math.Round(Median(allRatios), 4);

        var absErrors = validSamples
            .Select(s =>
            {
                var tag = NormalizeWorkloadTag(s.WorkloadTag);
                var factor = scaleFactors.TryGetValue(tag, out var f) ? f : scaleFactors["default"];
                var predictedAc = ComputePostCurvePredictedAc(s, calibratedCurve, rated) * factor;
                return Math.Abs(s.ExternalPPcAcWatts - predictedAc) / s.ExternalPPcAcWatts * 100.0;
            })
            .ToList();
        var medianError = Math.Round(Median(absErrors), 2);

        var nextVersion = IncrementVersion(baseProfile.Version);
        var updated = new CalibrationProfile
        {
            Version = nextVersion,
            UpdatedUtc = DateTimeOffset.UtcNow,
            WorkloadScaleFactors = scaleFactors,
            CalibratedPsuCurve = calibratedCurve,
            SampleCount = baseProfile.SampleCount + validSamples.Count,
            MedianErrorPercent = medianError,
            Notes = $"Calibrated from {validSamples.Count} external/internal pairs across {scaleFactors.Count} workload keys (PSU rated {rated:F0}W)."
        };

        _activeProfile = updated;
        PersistIfConfigured();
        return updated;
    }

    public CalibrationProfile GetActiveProfile() => _activeProfile;

    public IReadOnlyList<MonitorBrightnessCalibrationProfile> GetMonitorProfiles() =>
        _monitorProfiles.AsReadOnly();

    public MonitorBrightnessCalibrationProfile CalibrateMonitorBrightness(
        string monitorId,
        string monitorName,
        IReadOnlyList<MonitorCalibrationPoint> points,
        double standbyWatts = 0.5)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(monitorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(monitorName);
        ArgumentNullException.ThrowIfNull(points);

        var ordered = points
            .Where(p => double.IsFinite(p.BrightnessPercent) && double.IsFinite(p.MeasuredWatts) &&
                        p.BrightnessPercent is >= 0.0 and <= 100.0 && p.MeasuredWatts > 0.0)
            .OrderBy(p => p.BrightnessPercent)
            .ToList();

        double minW = 12.0;
        double maxW = 32.0;
        const double gamma = 1.2;

        if (ordered.Count >= 2)
        {
            var lowest = ordered[0];
            var highest = ordered[^1];

            var xLow = Math.Pow(lowest.BrightnessPercent / 100.0, gamma);
            var xHigh = Math.Pow(highest.BrightnessPercent / 100.0, gamma);
            var spanX = xHigh - xLow;

            if (spanX > 0.05)
            {
                var slope = Math.Max(0.0, (highest.MeasuredWatts - lowest.MeasuredWatts) / spanX);
                minW = Math.Max(1.0, lowest.MeasuredWatts - slope * xLow);
                maxW = minW + slope;
            }
            else
            {
                minW = ordered.Min(p => p.MeasuredWatts);
                maxW = ordered.Max(p => p.MeasuredWatts);
            }
        }
        else if (ordered.Count == 1)
        {
            var p = ordered[0];
            minW = Math.Max(1.0, p.MeasuredWatts * 0.45);
            maxW = Math.Max(minW + 2.0, p.MeasuredWatts / Math.Max(0.25, Math.Pow(p.BrightnessPercent / 100.0, gamma)));
        }

        var profile = new MonitorBrightnessCalibrationProfile
        {
            MonitorId = monitorId,
            MonitorName = monitorName,
            MinWatts = Math.Round(minW, 2),
            MaxWatts = Math.Round(maxW, 2),
            StandbyWatts = Math.Round(Math.Clamp(standbyWatts, 0.0, 10.0), 2),
            GammaExponent = gamma,
            UpdatedUtc = DateTimeOffset.UtcNow,
            Points = ordered
        };

        var existingIdx = _monitorProfiles.FindIndex(m => string.Equals(m.MonitorId, monitorId, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
        {
            _monitorProfiles[existingIdx] = profile;
        }
        else
        {
            _monitorProfiles.Add(profile);
        }

        PersistIfConfigured();
        return profile;
    }

    public static string NormalizeWorkloadTag(string? workloadTag)
    {
        if (string.IsNullOrWhiteSpace(workloadTag))
        {
            return "Custom";
        }

        var trimmed = workloadTag.Trim();
        foreach (var standard in StandardWorkloads)
        {
            if (string.Equals(trimmed, standard, StringComparison.OrdinalIgnoreCase))
            {
                return standard;
            }
        }

        return trimmed;
    }

    private static IReadOnlyList<PsuCurvePoint> BuildCalibratedPsuCurve(
        List<CalibrationSample> samples,
        double ratedWatts,
        IReadOnlyList<PsuCurvePoint> previousCurve)
    {
        var withLoad = samples
            .Where(s => s.PDcWatts > 0.0)
            .Select(s => (Load: Math.Clamp(s.PDcWatts / ratedWatts, 0.01, 1.20), Eff: s.EffectivePsuEfficiency))
            .ToList();

        if (withLoad.Count == 0)
        {
            return previousCurve;
        }

        var points = new List<PsuCurvePoint>();
        foreach (var anchor in PsuAnchorLoads)
        {
            var bin = withLoad
                .Where(x => Math.Abs(x.Load - anchor) <= 0.12)
                .Select(x => x.Eff)
                .ToList();

            if (bin.Count > 0)
            {
                points.Add(new PsuCurvePoint(anchor, Math.Round(Median(bin), 4)));
            }
        }

        if (points.Count < 2)
        {
            // Group into distinct observed loads if anchors were sparse.
            var sorted = withLoad.OrderBy(x => x.Load).ToList();
            if (sorted.Count >= 2 && (sorted[^1].Load - sorted[0].Load) >= 0.02)
            {
                var lowHalf = sorted.Take(sorted.Count / 2).ToList();
                var highHalf = sorted.Skip(sorted.Count / 2).ToList();
                points =
                [
                    new PsuCurvePoint(Math.Round(lowHalf.Average(x => x.Load), 3), Math.Round(Median(lowHalf.Select(x => x.Eff).ToList()), 4)),
                    new PsuCurvePoint(Math.Round(highHalf.Average(x => x.Load), 3), Math.Round(Median(highHalf.Select(x => x.Eff).ToList()), 4))
                ];
            }
            else
            {
                var avgEff = Median(sorted.Select(x => x.Eff).ToList());
                var avgLoad = Math.Clamp(sorted.Average(x => x.Load), 0.15, 0.90);
                points =
                [
                    new PsuCurvePoint(Math.Round(Math.Max(0.05, avgLoad - 0.15), 3), Math.Round(avgEff, 4)),
                    new PsuCurvePoint(Math.Round(avgLoad, 3), Math.Round(avgEff, 4)),
                    new PsuCurvePoint(Math.Round(Math.Min(1.00, avgLoad + 0.15), 3), Math.Round(avgEff, 4))
                ];
            }
        }

        return points.OrderBy(p => p.LoadFraction).ToList();
    }

    private static double ComputePostCurvePredictedAc(
        CalibrationSample sample,
        IReadOnlyList<PsuCurvePoint> calibratedCurve,
        double ratedWatts)
    {
        if (calibratedCurve.Count >= 2 && sample.PDcWatts > 0.0)
        {
            var load = Math.Clamp(sample.PDcWatts / ratedWatts, 0.01, 1.20);
            var eta = InterpolateEfficiency(calibratedCurve, load);
            if (eta > 0.0)
            {
                return sample.PDcWatts / eta;
            }
        }

        return sample.EstimatedPPcAcWatts;
    }

    private static double InterpolateEfficiency(IReadOnlyList<PsuCurvePoint> curve, double load)
    {
        if (load <= curve[0].LoadFraction)
        {
            return curve[0].Efficiency;
        }

        if (load >= curve[^1].LoadFraction)
        {
            return curve[^1].Efficiency;
        }

        for (var i = 0; i < curve.Count - 1; i++)
        {
            var a = curve[i];
            var b = curve[i + 1];
            if (load >= a.LoadFraction && load <= b.LoadFraction)
            {
                var span = b.LoadFraction - a.LoadFraction;
                if (span <= 1e-9)
                {
                    return a.Efficiency;
                }

                var t = (load - a.LoadFraction) / span;
                return Math.Clamp(a.Efficiency + t * (b.Efficiency - a.Efficiency), 0.30, 0.99);
            }
        }

        return curve[^1].Efficiency;
    }

    private static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
        {
            return 0.0;
        }

        var sorted = values.OrderBy(x => x).ToArray();
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 0
            ? (sorted[mid - 1] + sorted[mid]) / 2.0
            : sorted[mid];
    }

    private static CalibrationProfile CreateDefaultProfile() => new()
    {
        Version = "uncalibrated-v1",
        UpdatedUtc = DateTimeOffset.UtcNow,
        WorkloadScaleFactors = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
        CalibratedPsuCurve = Array.Empty<PsuCurvePoint>(),
        SampleCount = 0,
        MedianErrorPercent = 0.0,
        Notes = "Uncalibrated baseline profile."
    };

    private static string IncrementVersion(string currentVersion)
    {
        if (string.IsNullOrWhiteSpace(currentVersion) ||
            currentVersion.StartsWith("uncalibrated", StringComparison.OrdinalIgnoreCase))
        {
            return "calibrated-v1";
        }

        if (currentVersion.StartsWith("calibrated-v", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(currentVersion["calibrated-v".Length..], out var num))
        {
            return $"calibrated-v{num + 1}";
        }

        return "calibrated-v1";
    }

    private void PersistIfConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.PersistenceFilePath))
        {
            return;
        }

        try
        {
            CalibrationStorage.SaveBundle(
                _options.PersistenceFilePath,
                new CalibrationPersistenceBundle
                {
                    PsuAndWorkloadProfile = _activeProfile,
                    MonitorProfiles = _monitorProfiles.ToList()
                });
        }
        catch
        {
            // Non-fatal persistence error; active in-memory profile remains updated.
        }
    }
}
