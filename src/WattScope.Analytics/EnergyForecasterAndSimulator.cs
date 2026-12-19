using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Analytics;

public sealed class EnergyForecasterAndSimulator
{
    private readonly IBillingEngine _billingEngine;

    public EnergyForecasterAndSimulator(IBillingEngine billingEngine)
    {
        _billingEngine = billingEngine ?? throw new ArgumentNullException(nameof(billingEngine));
    }

    public ForecastResult ForecastCycleAndYear(
        decimal energySoFarKwh,
        DateOnly cycleStartDate,
        DateOnly cycleEndDate,
        DateOnly asOfDate,
        TariffSchedule schedule,
        decimal baseHouseholdKwh = 0m,
        BillingCalculationMode mode = BillingCalculationMode.EvnProgressive,
        decimal fixedRateVnd = 3000m,
        bool includeVat = true,
        IReadOnlyList<DailyEnergySlice>? recentDailySlices = null,
        DateOnly? firstTelemetryDateInCycle = null,
        double validTelemetryHours = 0.0,
        int validTelemetryDays = 0)
    {
        var daysInCycle = Math.Max(1, cycleEndDate.DayNumber - cycleStartDate.DayNumber + 1);
        var clampedAsOf = asOfDate < cycleStartDate
            ? cycleStartDate
            : (asOfDate > cycleEndDate ? cycleEndDate : asOfDate);
        var daysElapsed = Math.Max(1, clampedAsOf.DayNumber - cycleStartDate.DayNumber + 1);

        var safeEnergy = Math.Max(0m, energySoFarKwh);

        // Exclude pre-install days before FirstTelemetryDateInCycle so they are never treated as 0 kWh.
        DateOnly effectiveStart = cycleStartDate;
        if (firstTelemetryDateInCycle.HasValue)
        {
            var f = firstTelemetryDateInCycle.Value;
            effectiveStart = f < cycleStartDate ? cycleStartDate : (f > clampedAsOf ? clampedAsOf : f);
        }
        else if (recentDailySlices is { Count: > 0 })
        {
            var firstActiveSlice = recentDailySlices
                .Where(s => s.Date >= cycleStartDate && s.Date <= clampedAsOf && s.PcEnergyKwh > 0m)
                .OrderBy(s => s.Date)
                .FirstOrDefault();
            if (firstActiveSlice is not null)
            {
                effectiveStart = firstActiveSlice.Date;
            }
        }

        var observedSpanDays = Math.Max(1, clampedAsOf.DayNumber - effectiveStart.DayNumber + 1);
        var overallDailyRate = safeEnergy / observedSpanDays;

        // Blend recent 7-day trend with observed-span average when active daily slices exist
        var dailyRate = overallDailyRate;
        var trendSummary = "Linear active-day run-rate projection";

        if (recentDailySlices is not null)
        {
            var recent = recentDailySlices
                .Where(s => s.Date >= effectiveStart && s.Date <= clampedAsOf)
                .OrderByDescending(s => s.Date)
                .Take(7)
                .ToList();

            if (recent.Count >= 3)
            {
                var recentAvg = recent.Average(r => Math.Max(0m, r.PcEnergyKwh));
                dailyRate = (overallDailyRate * 0.40m) + (recentAvg * 0.60m);

                if (recentAvg > overallDailyRate * 1.10m)
                {
                    trendSummary = $"Trending upward (+{((recentAvg / Math.Max(0.0001m, overallDailyRate)) - 1m) * 100m:F0}% vs active average)";
                }
                else if (recentAvg < overallDailyRate * 0.90m)
                {
                    trendSummary = $"Trending downward (-{(1m - (recentAvg / Math.Max(0.0001m, overallDailyRate))) * 100m:F0}% vs active average)";
                }
                else
                {
                    trendSummary = "Steady daily consumption trend";
                }
            }
        }

        int effectiveValidDays = validTelemetryDays;
        if (effectiveValidDays <= 0 && recentDailySlices is not null)
        {
            effectiveValidDays = recentDailySlices
                .Where(s => s.Date >= effectiveStart && s.Date <= clampedAsOf && s.PcEnergyKwh > 0m)
                .Select(s => s.Date)
                .Distinct()
                .Count();
        }
        else if (effectiveValidDays <= 0 && safeEnergy > 0m)
        {
            effectiveValidDays = firstTelemetryDateInCycle.HasValue ? observedSpanDays : 1;
        }

        double safeValidHours = Math.Max(0.0, double.IsFinite(validTelemetryHours) ? validTelemetryHours : 0.0);
        bool hasCoverageInputs = validTelemetryHours > 0.0 || validTelemetryDays > 0 || firstTelemetryDateInCycle.HasValue || recentDailySlices is not null;
        bool hasSufficientData = hasCoverageInputs
            ? (safeValidHours >= 24.0 || effectiveValidDays >= 2)
            : (safeEnergy > 0m && daysElapsed >= 2);

        if (!hasSufficientData)
        {
            trendSummary = "Đang thu thập dữ liệu.";
        }

        var remainingDays = Math.Max(0, daysInCycle - daysElapsed);
        var projectedMonthKwh = Math.Round(safeEnergy + (dailyRate * remainingDays), 4, MidpointRounding.AwayFromZero);

        var monthBilling = _billingEngine.CalculateCost(new BillingInput
        {
            CycleStartDate = cycleStartDate,
            CycleEndDate = cycleEndDate,
            TotalPcEnergyKwh = projectedMonthKwh,
            BaseHouseholdEnergyKwh = Math.Max(0m, baseHouseholdKwh),
            CalculationMode = mode,
            Schedule = schedule,
            FixedRateVnd = fixedRateVnd,
            IncludeVat = includeVat
        });

        var projectedYearKwh = Math.Round(dailyRate * 365m, 4, MidpointRounding.AwayFromZero);
        var projectedYearCost = monthBilling.TotalCostIncVatVnd * 12m;

        return new ForecastResult(
            projectedMonthKwh,
            monthBilling.TotalCostIncVatVnd,
            projectedYearKwh,
            projectedYearCost,
            daysElapsed,
            daysInCycle,
            trendSummary)
        {
            ValidTelemetryHours = Math.Round(safeValidHours, 2),
            ValidTelemetryDays = effectiveValidDays,
            HasSufficientData = hasSufficientData,
            EffectiveStartDate = effectiveStart
        };
    }

    public SimulationResult SimulateScenario(
        SimulationScenario scenario,
        BillingCalculationMode mode = BillingCalculationMode.EvnProgressive,
        decimal fixedRateVnd = 3000m)
    {
        ArgumentNullException.ThrowIfNull(scenario);

        var hours = Math.Clamp(scenario.HoursPerDay, 0.0, 24.0);
        var days = Math.Clamp(scenario.DaysPerMonth, 0, 31);
        var kwhDelta = (decimal)(scenario.AdditionalOrDeltaWatts * hours * days / 1000.0);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var cycleStart = new DateOnly(today.Year, today.Month, 1);
        var cycleEnd = cycleStart.AddMonths(1).AddDays(-1);
        var baseKwh = Math.Max(0m, scenario.BaseHouseholdKwh);

        decimal monthlyCostDelta;
        if (kwhDelta >= 0m)
        {
            var withDelta = _billingEngine.CalculateCost(new BillingInput
            {
                CycleStartDate = cycleStart,
                CycleEndDate = cycleEnd,
                TotalPcEnergyKwh = kwhDelta,
                BaseHouseholdEnergyKwh = baseKwh,
                CalculationMode = mode,
                Schedule = scenario.Schedule,
                FixedRateVnd = fixedRateVnd,
                IncludeVat = scenario.IncludeVat
            });
            monthlyCostDelta = withDelta.TotalCostIncVatVnd;
        }
        else
        {
            var reduction = Math.Min(baseKwh, Math.Abs(kwhDelta));
            var newBase = Math.Max(0m, baseKwh - reduction);
            var saved = _billingEngine.CalculateCost(new BillingInput
            {
                CycleStartDate = cycleStart,
                CycleEndDate = cycleEnd,
                TotalPcEnergyKwh = reduction,
                BaseHouseholdEnergyKwh = newBase,
                CalculationMode = mode,
                Schedule = scenario.Schedule,
                FixedRateVnd = fixedRateVnd,
                IncludeVat = scenario.IncludeVat
            });
            monthlyCostDelta = -saved.TotalCostIncVatVnd;
        }

        var annualKwhDelta = kwhDelta * 12m;
        var annualCostDelta = monthlyCostDelta * 12m;
        var effectiveMarginalRate = kwhDelta != 0m
            ? Math.Round(Math.Abs(monthlyCostDelta / kwhDelta), 2, MidpointRounding.AwayFromZero)
            : 0m;

        return new SimulationResult(
            Math.Round(kwhDelta, 4, MidpointRounding.AwayFromZero),
            monthlyCostDelta,
            Math.Round(annualKwhDelta, 4, MidpointRounding.AwayFromZero),
            annualCostDelta,
            effectiveMarginalRate);
    }
}
