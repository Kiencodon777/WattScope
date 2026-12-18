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
        IReadOnlyList<DailyEnergySlice>? recentDailySlices = null)
    {
        var daysInCycle = Math.Max(1, cycleEndDate.DayNumber - cycleStartDate.DayNumber + 1);
        var clampedAsOf = asOfDate < cycleStartDate
            ? cycleStartDate
            : (asOfDate > cycleEndDate ? cycleEndDate : asOfDate);
        var daysElapsed = Math.Max(1, clampedAsOf.DayNumber - cycleStartDate.DayNumber + 1);

        var safeEnergy = Math.Max(0m, energySoFarKwh);
        var overallDailyRate = safeEnergy / daysElapsed;

        // Blend recent 7-day trend with cycle-to-date average when daily slices exist
        var dailyRate = overallDailyRate;
        var trendSummary = "Linear cycle-to-date run-rate projection";

        if (recentDailySlices is not null && recentDailySlices.Count >= 3)
        {
            var recent = recentDailySlices
                .Where(s => s.Date >= cycleStartDate && s.Date <= clampedAsOf)
                .OrderByDescending(s => s.Date)
                .Take(7)
                .ToList();

            if (recent.Count >= 3)
            {
                var recentAvg = recent.Average(r => Math.Max(0m, r.PcEnergyKwh));
                dailyRate = (overallDailyRate * 0.40m) + (recentAvg * 0.60m);

                if (recentAvg > overallDailyRate * 1.10m)
                {
                    trendSummary = $"Trending upward (+{((recentAvg / Math.Max(0.0001m, overallDailyRate)) - 1m) * 100m:F0}% vs cycle average)";
                }
                else if (recentAvg < overallDailyRate * 0.90m)
                {
                    trendSummary = $"Trending downward (-{(1m - (recentAvg / Math.Max(0.0001m, overallDailyRate))) * 100m:F0}% vs cycle average)";
                }
                else
                {
                    trendSummary = "Steady daily consumption trend";
                }
            }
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
            trendSummary);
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
