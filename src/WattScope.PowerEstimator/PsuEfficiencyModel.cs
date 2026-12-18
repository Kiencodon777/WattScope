using WattScope.Core.Enums;
using WattScope.Core.Models;

namespace WattScope.PowerEstimator;

/// <summary>
/// Piece-wise linear 80 PLUS and calibrated PSU efficiency curves eta(L)
/// where L = clamp(P_DC / PsuRatedWatts, 0.01, 1.20).
/// </summary>
public static class PsuEfficiencyModel
{
    public const double DefaultRatedWatts = 550.0;
    public const double MinLoadFraction = 0.01;
    public const double MaxLoadFraction = 1.20;

    private static readonly PsuCurvePoint[] UncertifiedCurve =
    [
        new(0.01, 0.52),
        new(0.05, 0.62),
        new(0.10, 0.68),
        new(0.20, 0.72),
        new(0.50, 0.75),
        new(1.00, 0.72),
        new(1.20, 0.70)
    ];

    private static readonly PsuCurvePoint[] StandardCurve =
    [
        new(0.01, 0.58),
        new(0.05, 0.68),
        new(0.10, 0.74),
        new(0.20, 0.80),
        new(0.50, 0.80),
        new(1.00, 0.80),
        new(1.20, 0.78)
    ];

    private static readonly PsuCurvePoint[] BronzeCurve =
    [
        new(0.01, 0.62),
        new(0.05, 0.72),
        new(0.10, 0.78),
        new(0.20, 0.82),
        new(0.50, 0.85),
        new(1.00, 0.82),
        new(1.20, 0.80)
    ];

    private static readonly PsuCurvePoint[] SilverCurve =
    [
        new(0.01, 0.65),
        new(0.05, 0.75),
        new(0.10, 0.81),
        new(0.20, 0.85),
        new(0.50, 0.88),
        new(1.00, 0.85),
        new(1.20, 0.83)
    ];

    private static readonly PsuCurvePoint[] GoldCurve =
    [
        new(0.01, 0.68),
        new(0.05, 0.78),
        new(0.10, 0.84),
        new(0.20, 0.87),
        new(0.50, 0.90),
        new(1.00, 0.87),
        new(1.20, 0.85)
    ];

    private static readonly PsuCurvePoint[] PlatinumCurve =
    [
        new(0.01, 0.70),
        new(0.05, 0.80),
        new(0.10, 0.86),
        new(0.20, 0.90),
        new(0.50, 0.92),
        new(1.00, 0.89),
        new(1.20, 0.87)
    ];

    private static readonly PsuCurvePoint[] TitaniumCurve =
    [
        new(0.01, 0.74),
        new(0.05, 0.84),
        new(0.10, 0.90),
        new(0.20, 0.92),
        new(0.50, 0.94),
        new(1.00, 0.90),
        new(1.20, 0.88)
    ];

    public static IReadOnlyList<PsuCurvePoint> GetCurvePoints(PsuConfig config, CalibrationProfile? calibration = null)
    {
        if (calibration is not null &&
            calibration.CalibratedPsuCurve.Count >= 2 &&
            config.EfficiencyTier == PsuEfficiencyTier.Calibrated)
        {
            return NormalizeCurve(calibration.CalibratedPsuCurve);
        }

        if (config.CustomCurvePoints is { Count: >= 2 })
        {
            return NormalizeCurve(config.CustomCurvePoints);
        }

        if (calibration is not null && calibration.CalibratedPsuCurve.Count >= 2)
        {
            return NormalizeCurve(calibration.CalibratedPsuCurve);
        }

        return config.EfficiencyTier switch
        {
            PsuEfficiencyTier.Uncertified => UncertifiedCurve,
            PsuEfficiencyTier.Standard80Plus => StandardCurve,
            PsuEfficiencyTier.Bronze80Plus => BronzeCurve,
            PsuEfficiencyTier.Silver80Plus => SilverCurve,
            PsuEfficiencyTier.Gold80Plus => GoldCurve,
            PsuEfficiencyTier.Platinum80Plus => PlatinumCurve,
            PsuEfficiencyTier.Titanium80Plus => TitaniumCurve,
            PsuEfficiencyTier.Calibrated => BronzeCurve,
            PsuEfficiencyTier.DirectTelemetry => BronzeCurve,
            _ => BronzeCurve
        };
    }

    public static (double LoadFraction, double Efficiency) Evaluate(
        double pDcWatts,
        PsuConfig config,
        CalibrationProfile? calibration = null)
    {
        var rated = config.RatedWatts > 10.0 && double.IsFinite(config.RatedWatts)
            ? config.RatedWatts
            : DefaultRatedWatts;

        var safeDc = Math.Max(0.0, double.IsFinite(pDcWatts) ? pDcWatts : 0.0);
        var loadFraction = Math.Clamp(safeDc / rated, MinLoadFraction, MaxLoadFraction);
        var curve = GetCurvePoints(config, calibration);

        var eff = Interpolate(curve, loadFraction);
        return (loadFraction, Math.Clamp(eff, 0.30, 0.99));
    }

    private static IReadOnlyList<PsuCurvePoint> NormalizeCurve(IReadOnlyList<PsuCurvePoint> raw)
    {
        var valid = raw
            .Where(p => double.IsFinite(p.LoadFraction) && double.IsFinite(p.Efficiency) &&
                        p.LoadFraction > 0.0 && p.Efficiency is > 0.20 and <= 0.99)
            .OrderBy(p => p.LoadFraction)
            .ToArray();

        return valid.Length >= 2 ? valid : BronzeCurve;
    }

    private static double Interpolate(IReadOnlyList<PsuCurvePoint> curve, double load)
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
                return a.Efficiency + t * (b.Efficiency - a.Efficiency);
            }
        }

        return curve[^1].Efficiency;
    }
}
