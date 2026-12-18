using System.Diagnostics;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.EnergyEngine;

public sealed record EnergyIntegratorOptions
{
    public SamplingPolicy SamplingPolicy { get; init; } = SamplingPolicy.Sec1;
    public double? MaxGapSeconds { get; init; }
    public double CounterWrapLimitWh { get; init; } = 4_294_967.296; // 2^32 mWh in Wh
    public long StopwatchFrequency { get; init; } = Stopwatch.Frequency;
    public bool IntegratePcAcOnly { get; init; } = false;
}

/// <summary>
/// Real-time energy integrator using monotonic clock ticks (Stopwatch.GetTimestamp)
/// for step duration, UTC timestamps for gap boundaries, trapezoidal integration,
/// hardware counter wrap/reset recovery, and power-state gap isolation.
/// </summary>
public sealed class EnergyIntegrator : IEnergyIntegrator
{
    private readonly EnergyIntegratorOptions _options;
    private readonly double _effectiveMaxGapSeconds;
    private readonly double _tickFrequency;

    private PowerBreakdown? _previous;
    private double? _lastCounterWh;
    private bool _isSuspended;
    private DateTimeOffset? _suspendedAtUtc;

    public EnergyIntegrator(EnergyIntegratorOptions? options = null)
    {
        _options = options ?? new EnergyIntegratorOptions();
        _effectiveMaxGapSeconds = _options.MaxGapSeconds is > 0.0
            ? _options.MaxGapSeconds.Value
            : SamplingPolicyHelper.GetMaxGapSeconds(_options.SamplingPolicy);
        _tickFrequency = _options.StopwatchFrequency > 0
            ? _options.StopwatchFrequency
            : Stopwatch.Frequency;
    }

    public double MaxGapSeconds => _effectiveMaxGapSeconds;

    public EnergyDeltaResult Integrate(PowerBreakdown current, double? externalCounterWh = null)
    {
        ArgumentNullException.ThrowIfNull(current);

        // If we resumed without an explicit Resume call, close the sleep gap cleanly without extrapolating.
        if (_isSuspended)
        {
            var gapStart = _suspendedAtUtc ?? current.TimestampUtc;
            _isSuspended = false;
            _suspendedAtUtc = null;
            _previous = IsPowerValid(current) ? current : null;
            UpdateBaselineCounterIfValid(externalCounterWh);

            var sleepGap = new EnergyGapRecord(
                Guid.NewGuid().ToString("N"),
                gapStart,
                current.TimestampUtc,
                EnergyGapReason.SleepOrHibernate,
                UnmeasuredEstimateFlag: false,
                "Resumed from system sleep/hibernate without extrapolating pre-sleep power.");

            return new EnergyDeltaResult(0.0, 0.0, IntegrationMethod.GapSkipped, sleepGap, false);
        }

        if (!IsPowerValid(current))
        {
            var gapStart = _previous?.TimestampUtc ?? current.TimestampUtc;
            _previous = null;
            var disconnectedGap = new EnergyGapRecord(
                Guid.NewGuid().ToString("N"),
                gapStart,
                current.TimestampUtc,
                EnergyGapReason.SensorDisconnected,
                UnmeasuredEstimateFlag: false,
                "Power sample unavailable or invalid; skipped trapezoidal integration.");
            return new EnergyDeltaResult(0.0, 0.0, IntegrationMethod.GapSkipped, disconnectedGap, false);
        }

        // First valid sample establishes baseline.
        if (_previous is null)
        {
            _previous = current;
            UpdateBaselineCounterIfValid(externalCounterWh);
            return new EnergyDeltaResult(0.0, 0.0, IntegrationMethod.Trapezoidal, null, false);
        }

        var dtSeconds = ComputeDeltaTimeSeconds(_previous, current);
        if (dtSeconds <= 0.0 || !double.IsFinite(dtSeconds))
        {
            _previous = current;
            UpdateBaselineCounterIfValid(externalCounterWh);
            return new EnergyDeltaResult(0.0, 0.0, IntegrationMethod.GapSkipped, null, false);
        }

        var prevWatts = SelectPowerWatts(_previous);
        var currWatts = SelectPowerWatts(current);

        // Check if hardware/smart-meter cumulative energy counter is available.
        if (externalCounterWh.HasValue && double.IsFinite(externalCounterWh.Value) && externalCounterWh.Value >= 0.0)
        {
            var currCounter = externalCounterWh.Value;
            if (_lastCounterWh.HasValue)
            {
                var prevCounter = _lastCounterWh.Value;
                if (currCounter >= prevCounter)
                {
                    var deltaKwh = (currCounter - prevCounter) / 1000.0;
                    _lastCounterWh = currCounter;
                    _previous = current;
                    return new EnergyDeltaResult(deltaKwh, dtSeconds, IntegrationMethod.HardwareCounter, null, false);
                }

                // currCounter < prevCounter: check 32-bit / wrap-around threshold vs counter reset.
                var wrapLimit = _options.CounterWrapLimitWh;
                if (wrapLimit > 0.0 && prevCounter > 0.9 * wrapLimit && currCounter < 0.1 * wrapLimit)
                {
                    var wrappedDeltaWh = (wrapLimit - prevCounter) + currCounter;
                    var deltaKwh = wrappedDeltaWh / 1000.0;
                    _lastCounterWh = currCounter;
                    _previous = current;
                    return new EnergyDeltaResult(deltaKwh, dtSeconds, IntegrationMethod.CounterWrapped, null, false);
                }

                // Counter reset detected: re-baseline counter, do NOT subtract negative delta,
                // and fall back to trapezoidal power integration for the live step if within MaxGapSeconds.
                _lastCounterWh = currCounter;
                if (dtSeconds <= _effectiveMaxGapSeconds)
                {
                    var fallbackKwh = ((prevWatts + currWatts) / 2.0) * dtSeconds / 3_600_000.0;
                    _previous = current;
                    return new EnergyDeltaResult(fallbackKwh, dtSeconds, IntegrationMethod.Trapezoidal, null, CounterResetDetected: true);
                }

                var resetGap = new EnergyGapRecord(
                    Guid.NewGuid().ToString("N"),
                    _previous.TimestampUtc,
                    current.TimestampUtc,
                    EnergyGapReason.SensorDisconnected,
                    UnmeasuredEstimateFlag: false,
                    "Counter reset occurred across a sampling gap exceeding MaxGapSeconds.");
                _previous = current;
                return new EnergyDeltaResult(0.0, dtSeconds, IntegrationMethod.GapSkipped, resetGap, CounterResetDetected: true);
            }

            _lastCounterWh = currCounter;
        }

        // Standard trapezoidal integration guard against excessive sampling gaps.
        if (dtSeconds > _effectiveMaxGapSeconds)
        {
            var gap = new EnergyGapRecord(
                Guid.NewGuid().ToString("N"),
                _previous.TimestampUtc,
                current.TimestampUtc,
                EnergyGapReason.SensorDisconnected,
                UnmeasuredEstimateFlag: false,
                $"Sampling gap of {dtSeconds:F1}s exceeded MaxGapSeconds ({_effectiveMaxGapSeconds:F1}s); pre-gap power was not extrapolated.");
            _previous = current;
            return new EnergyDeltaResult(0.0, dtSeconds, IntegrationMethod.GapSkipped, gap, false);
        }

        var energyKwh = ((prevWatts + currWatts) / 2.0) * dtSeconds / 3_600_000.0;
        _previous = current;
        return new EnergyDeltaResult(energyKwh, dtSeconds, IntegrationMethod.Trapezoidal, null, false);
    }

    public EnergyGapRecord? OnPowerTransition(PowerTransitionKind kind, DateTimeOffset utc, long monotonicTicks)
    {
        switch (kind)
        {
            case PowerTransitionKind.Suspend:
                _isSuspended = true;
                _suspendedAtUtc = _previous?.TimestampUtc ?? utc;
                _previous = null;
                return null;

            case PowerTransitionKind.Resume:
                var startUtc = _suspendedAtUtc ?? _previous?.TimestampUtc ?? utc;
                _isSuspended = false;
                _suspendedAtUtc = null;
                _previous = null;
                return new EnergyGapRecord(
                    Guid.NewGuid().ToString("N"),
                    startUtc,
                    utc,
                    EnergyGapReason.SleepOrHibernate,
                    UnmeasuredEstimateFlag: false,
                    "System sleep/hibernate period isolated without power extrapolation.");

            case PowerTransitionKind.CleanShutdown:
                _previous = null;
                _isSuspended = false;
                _suspendedAtUtc = null;
                return null;

            case PowerTransitionKind.Startup:
                _previous = null;
                _isSuspended = false;
                _suspendedAtUtc = null;
                return null;

            default:
                return null;
        }
    }

    public EnergyGapRecord? ReconcileStartupGap(DateTimeOffset? lastPersistedUtc, DateTimeOffset startupUtc, bool hadCleanShutdown)
    {
        if (!lastPersistedUtc.HasValue)
        {
            return null;
        }

        var gapSeconds = (startupUtc - lastPersistedUtc.Value).TotalSeconds;
        if (gapSeconds <= _effectiveMaxGapSeconds)
        {
            return null;
        }

        var reason = hadCleanShutdown
            ? EnergyGapReason.ShutdownOrRestart
            : EnergyGapReason.CrashOrPowerLoss;

        var note = hadCleanShutdown
            ? $"Clean shutdown/restart offline interval ({gapSeconds:F1}s) recorded as unmeasured gap."
            : $"Unexpected crash or power loss offline interval ({gapSeconds:F1}s) detected on startup.";

        return new EnergyGapRecord(
            Guid.NewGuid().ToString("N"),
            lastPersistedUtc.Value,
            startupUtc,
            reason,
            UnmeasuredEstimateFlag: false,
            note);
    }

    private double ComputeDeltaTimeSeconds(PowerBreakdown prev, PowerBreakdown curr)
    {
        if (curr.MonotonicTicks > 0 || prev.MonotonicTicks > 0)
        {
            if (curr.MonotonicTicks >= prev.MonotonicTicks)
            {
                return (curr.MonotonicTicks - prev.MonotonicTicks) / _tickFrequency;
            }

            // Monotonic counter wrapped or reset unexpectedly -> do not extrapolate.
            return -1.0;
        }

        return (curr.TimestampUtc - prev.TimestampUtc).TotalSeconds;
    }

    private double SelectPowerWatts(PowerBreakdown breakdown) =>
        _options.IntegratePcAcOnly ? breakdown.PPcAcWatts : breakdown.PTotalWatts;

    private bool IsPowerValid(PowerBreakdown breakdown)
    {
        if (breakdown.OverallMeasurementType == MeasurementType.Unavailable)
        {
            return false;
        }

        var watts = SelectPowerWatts(breakdown);
        return double.IsFinite(watts) && watts >= 0.0 && watts <= 50_000.0;
    }

    private void UpdateBaselineCounterIfValid(double? externalCounterWh)
    {
        if (externalCounterWh.HasValue && double.IsFinite(externalCounterWh.Value) && externalCounterWh.Value >= 0.0)
        {
            _lastCounterWh = externalCounterWh.Value;
        }
    }
}
