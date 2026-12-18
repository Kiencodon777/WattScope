using WattScope.Core.Enums;
using WattScope.Core.Models;
using WattScope.EnergyEngine;
using Xunit;

namespace WattScope.Tests;

public sealed class EnergyEngineTests
{
    private const long TickFreq = 10_000_000L; // 10 MHz deterministic monotonic clock (1 tick = 100 ns)

    private static PowerBreakdown MakeBreakdown(
        double pTotalWatts,
        DateTimeOffset timestampUtc,
        long monotonicTicks,
        double? pPcAcWatts = null,
        MeasurementType measurementType = MeasurementType.HardwareReported) => new()
    {
        TimestampUtc = timestampUtc,
        MonotonicTicks = monotonicTicks,
        PDcWatts = pTotalWatts * 0.85,
        PPcAcWatts = pPcAcWatts ?? pTotalWatts,
        PPsuLossWatts = pTotalWatts * 0.10,
        PMonitorsWatts = 0.0,
        PExternalWatts = 0.0,
        PTotalWatts = pTotalWatts,
        PsuEfficiency = 0.85,
        PsuLoadFraction = 0.40,
        OperatingMode = OperatingMode.SoftwareEstimation,
        OverallMeasurementType = measurementType,
        OverallConfidence = measurementType == MeasurementType.Unavailable
            ? ConfidenceInfo.None("Unavailable")
            : ConfidenceInfo.High()
    };

    [Theory]
    [InlineData(100.0, 10.0, 1.0)]
    [InlineData(200.0, 5.0, 1.0)]
    [InlineData(500.0, 2.0, 1.0)]
    [InlineData(1000.0, 1.0, 1.0)]
    [InlineData(300.0, 8.0, 2.4)]
    public void ConstantPowerIntegration_ExactKwhInvariants(double watts, double hours, double expectedKwh)
    {
        var integrator = new EnergyIntegrator(new EnergyIntegratorOptions
        {
            SamplingPolicy = SamplingPolicy.Sec5,
            MaxGapSeconds = 60.0,
            StopwatchFrequency = TickFreq
        });

        var startUtc = new DateTimeOffset(2026, 11, 15, 0, 0, 0, TimeSpan.Zero);
        long ticks = 1_000_000L;
        int totalSteps = (int)(hours * 3600.0 / 5.0);

        double totalKwh = 0.0;
        for (int i = 0; i <= totalSteps; i++)
        {
            var ts = startUtc.AddSeconds(i * 5.0);
            var stepTicks = ticks + i * 5L * TickFreq;
            var res = integrator.Integrate(MakeBreakdown(watts, ts, stepTicks));
            totalKwh += res.DeltaKwh;
        }

        Assert.Equal(expectedKwh, totalKwh, precision: 9);
    }

    [Fact]
    public void VariablePowerAndIrregularSamplingIntervals_MatchesAnalyticalTrapezoidIntegral()
    {
        // Analytical piecewise-linear / quadratic profile over 14.0 seconds total:
        // P(t) = 100 + 20 * t (exact trapezoid matches exact integral of linear function)
        // Intervals: 0.5s, 1.2s, 3.7s, 5.0s, 3.6s -> sum = 14.0s
        // Analytical integral = \int_0^14 (100 + 20t) dt = [100t + 10t^2]_0^14 = 1400 + 1960 = 3360 W*s = 3360 / 3_600_000 kWh
        double[] intervals = [0.5, 1.2, 3.7, 5.0, 3.6];
        var integrator = new EnergyIntegrator(new EnergyIntegratorOptions
        {
            SamplingPolicy = SamplingPolicy.Sec2,
            StopwatchFrequency = TickFreq
        });

        var t0 = new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);
        long baseTicks = 5_000_000L;
        double elapsed = 0.0;
        double integratedKwh = 0.0;

        var first = integrator.Integrate(MakeBreakdown(100.0, t0, baseTicks));
        Assert.Equal(0.0, first.DeltaKwh);

        foreach (var dt in intervals)
        {
            elapsed += dt;
            double p = 100.0 + 20.0 * elapsed;
            var ts = t0.AddSeconds(elapsed);
            var currTicks = baseTicks + (long)Math.Round(elapsed * TickFreq);
            var res = integrator.Integrate(MakeBreakdown(p, ts, currTicks));

            Assert.Equal(IntegrationMethod.Trapezoidal, res.IntegrationMethod);
            Assert.Equal(dt, res.DeltaTimeSeconds, precision: 6);
            integratedKwh += res.DeltaKwh;
        }

        double expectedKwh = (100.0 * 14.0 + 10.0 * 14.0 * 14.0) / 3_600_000.0;
        Assert.Equal(expectedKwh, integratedKwh, precision: 12);
    }

    [Fact]
    public void SleepAndHibernateTransitions_IsolateGapWithZeroExtrapolationAndZeroFakePower()
    {
        var integrator = new EnergyIntegrator(new EnergyIntegratorOptions
        {
            SamplingPolicy = SamplingPolicy.Sec1,
            StopwatchFrequency = TickFreq
        });

        var t0 = new DateTimeOffset(2026, 11, 10, 22, 0, 0, TimeSpan.Zero);
        long ticks0 = 10_000_000L;

        integrator.Integrate(MakeBreakdown(250.0, t0, ticks0));
        var preSleep = integrator.Integrate(MakeBreakdown(250.0, t0.AddSeconds(2), ticks0 + 2 * TickFreq));
        double expectedBeforeSleep = 250.0 * 2.0 / 3_600_000.0;
        Assert.Equal(expectedBeforeSleep, preSleep.DeltaKwh, precision: 12);

        // System suspends for 6 hours
        var suspendUtc = t0.AddSeconds(2);
        var suspendGap = integrator.OnPowerTransition(PowerTransitionKind.Suspend, suspendUtc, ticks0 + 2 * TickFreq);
        Assert.Null(suspendGap);

        var resumeUtc = suspendUtc.AddHours(6);
        var resumeTicks = ticks0 + (2L + 6L * 3600L) * TickFreq;
        var resumeGap = integrator.OnPowerTransition(PowerTransitionKind.Resume, resumeUtc, resumeTicks);
        Assert.NotNull(resumeGap);
        Assert.Equal(EnergyGapReason.SleepOrHibernate, resumeGap!.Reason);
        Assert.False(resumeGap.UnmeasuredEstimateFlag);
        Assert.Equal(suspendUtc, resumeGap.StartUtc);
        Assert.Equal(resumeUtc, resumeGap.EndUtc);

        // First sample after resume sets fresh baseline; must NOT extrapolate 250W across 6 hours or bridge with 0W
        var postResumeFirst = integrator.Integrate(MakeBreakdown(120.0, resumeUtc.AddSeconds(1), resumeTicks + TickFreq));
        Assert.Equal(0.0, postResumeFirst.DeltaKwh);

        var postResumeSecond = integrator.Integrate(MakeBreakdown(120.0, resumeUtc.AddSeconds(2), resumeTicks + 2 * TickFreq));
        Assert.Equal(120.0 * 1.0 / 3_600_000.0, postResumeSecond.DeltaKwh, precision: 12);
    }

    [Fact]
    public void SuspendWithoutExplicitResumeCall_ClosesSleepGapOnNextSample()
    {
        var integrator = new EnergyIntegrator(new EnergyIntegratorOptions
        {
            SamplingPolicy = SamplingPolicy.Sec1,
            StopwatchFrequency = TickFreq
        });

        var t0 = new DateTimeOffset(2026, 11, 10, 1, 0, 0, TimeSpan.Zero);
        integrator.Integrate(MakeBreakdown(180.0, t0, TickFreq));
        integrator.OnPowerTransition(PowerTransitionKind.Suspend, t0, TickFreq);

        var afterSleep = t0.AddHours(2);
        var res = integrator.Integrate(MakeBreakdown(180.0, afterSleep, TickFreq + 7200L * TickFreq));

        Assert.Equal(IntegrationMethod.GapSkipped, res.IntegrationMethod);
        Assert.Equal(0.0, res.DeltaKwh);
        Assert.NotNull(res.GapRecord);
        Assert.Equal(EnergyGapReason.SleepOrHibernate, res.GapRecord!.Reason);
    }

    [Fact]
    public void StartupGapReconciliation_DistinguishesCrashFromCleanShutdown()
    {
        var integrator = new EnergyIntegrator(new EnergyIntegratorOptions
        {
            SamplingPolicy = SamplingPolicy.Sec1,
            MaxGapSeconds = 15.0
        });

        var lastPersisted = new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero);

        // Within MaxGapSeconds -> no gap record
        Assert.Null(integrator.ReconcileStartupGap(lastPersisted, lastPersisted.AddSeconds(10), hadCleanShutdown: false));
        Assert.Null(integrator.ReconcileStartupGap(null, lastPersisted.AddHours(1), hadCleanShutdown: false));

        // Crash / power loss (> MaxGapSeconds without clean shutdown)
        var crashGap = integrator.ReconcileStartupGap(lastPersisted, lastPersisted.AddMinutes(45), hadCleanShutdown: false);
        Assert.NotNull(crashGap);
        Assert.Equal(EnergyGapReason.CrashOrPowerLoss, crashGap!.Reason);
        Assert.False(crashGap.UnmeasuredEstimateFlag);

        // Clean shutdown (> MaxGapSeconds with clean shutdown marker)
        var shutdownGap = integrator.ReconcileStartupGap(lastPersisted, lastPersisted.AddHours(8), hadCleanShutdown: true);
        Assert.NotNull(shutdownGap);
        Assert.Equal(EnergyGapReason.ShutdownOrRestart, shutdownGap!.Reason);
        Assert.False(shutdownGap.UnmeasuredEstimateFlag);
    }

    [Fact]
    public void UnavailableOrExcessiveSamplingGap_EmitsGapSkippedWithoutZeroInjection()
    {
        var integrator = new EnergyIntegrator(new EnergyIntegratorOptions
        {
            SamplingPolicy = SamplingPolicy.Sec1,
            StopwatchFrequency = TickFreq
        });

        var t0 = new DateTimeOffset(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
        integrator.Integrate(MakeBreakdown(300.0, t0, 10 * TickFreq));

        // 25s gap > MaxGapSeconds (15s)
        var bigGap = integrator.Integrate(MakeBreakdown(300.0, t0.AddSeconds(25), 35 * TickFreq));
        Assert.Equal(IntegrationMethod.GapSkipped, bigGap.IntegrationMethod);
        Assert.Equal(0.0, bigGap.DeltaKwh);
        Assert.NotNull(bigGap.GapRecord);
        Assert.Equal(EnergyGapReason.SensorDisconnected, bigGap.GapRecord!.Reason);

        // Sensor unavailable
        var unavail = integrator.Integrate(MakeBreakdown(0.0, t0.AddSeconds(26), 36 * TickFreq, measurementType: MeasurementType.Unavailable));
        Assert.Equal(IntegrationMethod.GapSkipped, unavail.IntegrationMethod);
        Assert.Equal(0.0, unavail.DeltaKwh);
        Assert.NotNull(unavail.GapRecord);
        Assert.Equal(EnergyGapReason.SensorDisconnected, unavail.GapRecord!.Reason);
    }

    [Fact]
    public void HardwareCounterDelta_WrapAroundAndCounterResetGuard()
    {
        const double wrapLimitWh = 1000.0;
        var integrator = new EnergyIntegrator(new EnergyIntegratorOptions
        {
            SamplingPolicy = SamplingPolicy.Sec1,
            CounterWrapLimitWh = wrapLimitWh,
            StopwatchFrequency = TickFreq
        });

        var t0 = new DateTimeOffset(2026, 11, 14, 9, 0, 0, TimeSpan.Zero);
        long ticks = TickFreq;

        // Baseline at 950 Wh (> 0.9 * 1000)
        var b0 = integrator.Integrate(MakeBreakdown(360.0, t0, ticks), externalCounterWh: 950.0);
        Assert.Equal(0.0, b0.DeltaKwh);

        // Normal counter advance: 950 -> 960 Wh = 0.01 kWh
        var b1 = integrator.Integrate(MakeBreakdown(360.0, t0.AddSeconds(1), ticks + TickFreq), externalCounterWh: 960.0);
        Assert.Equal(IntegrationMethod.HardwareCounter, b1.IntegrationMethod);
        Assert.Equal(0.01, b1.DeltaKwh, precision: 9);
        Assert.False(b1.CounterResetDetected);

        // 32-bit wrap-around: 960 -> 15 Wh across wrapLimit 1000 => (1000 - 960) + 15 = 55 Wh = 0.055 kWh
        var b2 = integrator.Integrate(MakeBreakdown(360.0, t0.AddSeconds(2), ticks + 2 * TickFreq), externalCounterWh: 15.0);
        Assert.Equal(IntegrationMethod.CounterWrapped, b2.IntegrationMethod);
        Assert.Equal(0.055, b2.DeltaKwh, precision: 9);
        Assert.False(b2.CounterResetDetected);

        // Advance to 250 Wh (not near wrap limit)
        var b3 = integrator.Integrate(MakeBreakdown(360.0, t0.AddSeconds(3), ticks + 3 * TickFreq), externalCounterWh: 250.0);
        Assert.Equal(0.235, b3.DeltaKwh, precision: 9);

        // Counter reset: 250 -> 2.0 Wh (curr < prev, not wrap). Must flag CounterResetDetected,
        // NOT subtract negative delta, and fall back to trapezoidal power integration (360W * 1s = 0.0001 kWh).
        var b4 = integrator.Integrate(MakeBreakdown(360.0, t0.AddSeconds(4), ticks + 4 * TickFreq), externalCounterWh: 2.0);
        Assert.True(b4.CounterResetDetected);
        Assert.Equal(IntegrationMethod.Trapezoidal, b4.IntegrationMethod);
        Assert.Equal(360.0 / 3_600_000.0, b4.DeltaKwh, precision: 12);

        // Next step resumes clean hardware counter tracking from new baseline 2.0 Wh -> 12.0 Wh
        var b5 = integrator.Integrate(MakeBreakdown(360.0, t0.AddSeconds(5), ticks + 5 * TickFreq), externalCounterWh: 12.0);
        Assert.False(b5.CounterResetDetected);
        Assert.Equal(IntegrationMethod.HardwareCounter, b5.IntegrationMethod);
        Assert.Equal(0.01, b5.DeltaKwh, precision: 9);
    }

    [Fact]
    public void MonotonicClock_IsImmuneToWallClockJumpTimezoneAndLeapYearTransitions()
    {
        var integrator = new EnergyIntegrator(new EnergyIntegratorOptions
        {
            SamplingPolicy = SamplingPolicy.Sec1,
            StopwatchFrequency = TickFreq
        });

        // Leap year boundary: 2024-02-29 23:59:59+07:00, then simulate NTP clock jump backwards by 1 hour
        // and timezone offset shift while monotonic ticks advance strictly by 2.0s.
        var wallBefore = new DateTimeOffset(2024, 2, 29, 23, 59, 59, TimeSpan.FromHours(7));
        var wallJumpedBack = new DateTimeOffset(2024, 2, 29, 23, 0, 1, TimeSpan.FromHours(0));

        integrator.Integrate(MakeBreakdown(500.0, wallBefore, 100 * TickFreq));
        var res = integrator.Integrate(MakeBreakdown(500.0, wallJumpedBack, 102 * TickFreq));

        Assert.Equal(IntegrationMethod.Trapezoidal, res.IntegrationMethod);
        Assert.Equal(2.0, res.DeltaTimeSeconds, precision: 9);
        Assert.Equal(500.0 * 2.0 / 3_600_000.0, res.DeltaKwh, precision: 12);
    }

    [Fact]
    public void IntegratePcAcOnlyOption_SelectsPPcAcInsteadOfPTotal()
    {
        var integrator = new EnergyIntegrator(new EnergyIntegratorOptions
        {
            SamplingPolicy = SamplingPolicy.Sec1,
            IntegratePcAcOnly = true,
            StopwatchFrequency = TickFreq
        });

        var t0 = new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
        integrator.Integrate(MakeBreakdown(pTotalWatts: 300.0, t0, 10 * TickFreq, pPcAcWatts: 200.0));
        var res = integrator.Integrate(MakeBreakdown(pTotalWatts: 300.0, t0.AddSeconds(3600), (10 + 3600) * TickFreq, pPcAcWatts: 200.0));

        // MaxGapSeconds is 15s, so verify via 2s step instead
        var integrator2 = new EnergyIntegrator(new EnergyIntegratorOptions
        {
            SamplingPolicy = SamplingPolicy.Sec1,
            IntegratePcAcOnly = true,
            StopwatchFrequency = TickFreq
        });
        integrator2.Integrate(MakeBreakdown(pTotalWatts: 300.0, t0, 10 * TickFreq, pPcAcWatts: 200.0));
        var step = integrator2.Integrate(MakeBreakdown(pTotalWatts: 300.0, t0.AddSeconds(2), 12 * TickFreq, pPcAcWatts: 200.0));

        Assert.Equal(200.0 * 2.0 / 3_600_000.0, step.DeltaKwh, precision: 12);
    }
}
