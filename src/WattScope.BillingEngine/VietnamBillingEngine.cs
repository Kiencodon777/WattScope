using System.Globalization;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.BillingEngine;

public static class VietnamBillingFormatting
{
    public static readonly CultureInfo ViVnCulture = CultureInfo.GetCultureInfo("vi-VN");
    public static TimeZoneInfo VietnamTimeZone => EvnReferenceSeeds.GetVietnamTimeZone();

    public static string FormatVnd(decimal amountVnd) =>
        string.Format(ViVnCulture, "{0:N0} đ", Math.Round(amountVnd, 0, MidpointRounding.AwayFromZero));
}

/// <summary>
/// Exact decimal billing engine for Vietnam EVN progressive residential tiers,
/// fixed-rate, average-reference, household incremental billing, mid-cycle tariff/VAT/tier splits,
/// and Largest-Remainder daily cost attribution with 0 VND cycle drift.
/// </summary>
public sealed class VietnamBillingEngine : IBillingEngine
{
    public BillingResult CalculateCost(BillingInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Schedule);

        if (input.TotalPcEnergyKwh < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "TotalPcEnergyKwh cannot be negative.");
        }

        if (input.BaseHouseholdEnergyKwh < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "BaseHouseholdEnergyKwh cannot be negative.");
        }

        var hasMidCycle = input.MidCycleSubPeriods is { Count: > 0 };
        var subPeriods = hasMidCycle
            ? PrepareSubPeriods(input)
            : [new ResolvedSubPeriod(
                input.CycleStartDate,
                input.CycleEndDate >= input.CycleStartDate ? input.CycleEndDate : input.CycleStartDate,
                input.Schedule,
                BuildProratedTiers(input.Schedule.Tiers, 1m),
                input.TotalPcEnergyKwh,
                input.BaseHouseholdEnergyKwh)];

        decimal sumExVatRaw = 0m;
        decimal sumVatRaw = 0m;
        var tierAccumulators = new List<TierCostLine>();

        foreach (var sp in subPeriods)
        {
            var (exVatRaw, lines) = EvaluateSubPeriodExVat(
                input.CalculationMode,
                sp.Schedule,
                sp.ProratedTiers,
                input.FixedRateVnd,
                sp.BaseEnergyKwh,
                sp.PcEnergyKwh);

            var vatRaw = input.IncludeVat ? exVatRaw * sp.Schedule.VatRate : 0m;
            sumExVatRaw += exVatRaw;
            sumVatRaw += vatRaw;

            if (!hasMidCycle)
            {
                tierAccumulators.AddRange(lines);
            }
            else
            {
                MergeTierLines(tierAccumulators, lines);
            }
        }

        var totalExVat = Math.Round(sumExVatRaw, 0, MidpointRounding.AwayFromZero);
        var totalIncVat = Math.Round(sumExVatRaw + sumVatRaw, 0, MidpointRounding.AwayFromZero);
        var totalVat = totalIncVat - totalExVat;

        var dailySlices = ResolveDailySlices(input);
        var dailyAttributions = ReconcileDailyCosts(
            input,
            subPeriods,
            dailySlices,
            totalExVat,
            totalVat);

        return new BillingResult
        {
            CycleStartDate = input.CycleStartDate,
            CycleEndDate = input.CycleEndDate,
            TotalPcEnergyKwh = input.TotalPcEnergyKwh,
            BaseHouseholdEnergyKwh = input.BaseHouseholdEnergyKwh,
            TotalCostExVatVnd = totalExVat,
            VatVnd = totalVat,
            TotalCostIncVatVnd = totalIncVat,
            TierBreakdown = tierAccumulators,
            DailyAttributions = dailyAttributions,
            CalculationMode = input.CalculationMode,
            TariffVersionId = subPeriods[^1].Schedule.VersionId
        };
    }

    private sealed record ResolvedSubPeriod(
        DateOnly StartDate,
        DateOnly EndDate,
        TariffSchedule Schedule,
        IReadOnlyList<TariffTier> ProratedTiers,
        decimal PcEnergyKwh,
        decimal BaseEnergyKwh);

    private static List<ResolvedSubPeriod> PrepareSubPeriods(BillingInput input)
    {
        var rawPeriods = input.MidCycleSubPeriods!;
        var ordered = rawPeriods.OrderBy(p => p.StartDateInclusive).ToList();

        var dayCounts = ordered
            .Select(p => Math.Max(1, p.EndDateInclusive.DayNumber - p.StartDateInclusive.DayNumber + 1))
            .ToArray();
        var totalDays = dayCounts.Sum();

        // Partition PC energy: respect exact user-entered readings where provided; distribute remainder proportionally by days.
        var exactPcSum = ordered.Where(p => p.ExactPcEnergyKwh.HasValue).Sum(p => p.ExactPcEnergyKwh!.Value);
        var nonExactPcDays = ordered
            .Select((p, idx) => p.ExactPcEnergyKwh.HasValue ? 0 : dayCounts[idx])
            .Sum();
        var remainingPc = Math.Max(0m, input.TotalPcEnergyKwh - exactPcSum);

        // Partition Base household energy identically.
        var exactBaseSum = ordered.Where(p => p.ExactBaseEnergyKwh.HasValue).Sum(p => p.ExactBaseEnergyKwh!.Value);
        var nonExactBaseDays = ordered
            .Select((p, idx) => p.ExactBaseEnergyKwh.HasValue ? 0 : dayCounts[idx])
            .Sum();
        var remainingBase = Math.Max(0m, input.BaseHouseholdEnergyKwh - exactBaseSum);

        var resolved = new List<ResolvedSubPeriod>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var p = ordered[i];
            var days = dayCounts[i];
            var factor = (decimal)days / totalDays;

            var pcKwh = p.ExactPcEnergyKwh ??
                        (nonExactPcDays > 0 ? remainingPc * days / nonExactPcDays : 0m);
            var baseKwh = p.ExactBaseEnergyKwh ??
                          (nonExactBaseDays > 0 ? remainingBase * days / nonExactBaseDays : 0m);

            resolved.Add(new ResolvedSubPeriod(
                p.StartDateInclusive,
                p.EndDateInclusive,
                p.Schedule,
                BuildProratedTiers(p.Schedule.Tiers, factor),
                pcKwh,
                baseKwh));
        }

        return resolved;
    }

    private static IReadOnlyList<TariffTier> BuildProratedTiers(IReadOnlyList<TariffTier> sourceTiers, decimal factor)
    {
        var sorted = sourceTiers.OrderBy(t => t.TierNumber).ThenBy(t => t.FromKwhInclusive).ToList();
        if (factor == 1m)
        {
            return sorted;
        }

        var result = new List<TariffTier>(sorted.Count);
        decimal cursor = 0m;
        foreach (var tier in sorted)
        {
            if (tier.ToKwhExclusive.HasValue)
            {
                var width = (tier.ToKwhExclusive.Value - tier.FromKwhInclusive) * factor;
                var next = cursor + width;
                result.Add(new TariffTier(tier.TierNumber, cursor, next, tier.UnitPriceExVatVnd));
                cursor = next;
            }
            else
            {
                result.Add(new TariffTier(tier.TierNumber, cursor, null, tier.UnitPriceExVatVnd));
            }
        }

        return result;
    }

    private static (decimal CostExVat, List<TierCostLine> Lines) EvaluateSubPeriodExVat(
        BillingCalculationMode mode,
        TariffSchedule schedule,
        IReadOnlyList<TariffTier> tiers,
        decimal fixedRateVnd,
        decimal baseKwh,
        decimal pcKwh)
    {
        switch (mode)
        {
            case BillingCalculationMode.FixedRate:
            {
                var cost = pcKwh * fixedRateVnd;
                return (cost, [new TierCostLine(1, 0m, null, pcKwh, fixedRateVnd, cost)]);
            }

            case BillingCalculationMode.AverageReference:
            {
                var rate = schedule.AverageReferenceRateVnd ?? ComputeSimpleAverageRate(tiers);
                var cost = pcKwh * rate;
                return (cost, [new TierCostLine(1, 0m, null, pcKwh, rate, cost)]);
            }

            case BillingCalculationMode.HouseholdIncremental:
            {
                var (combinedCost, combinedLines) = EvaluateProgressive(tiers, baseKwh + pcKwh);
                var (baseCost, baseLines) = EvaluateProgressive(tiers, baseKwh);
                var diffLines = new List<TierCostLine>(tiers.Count);

                for (var i = 0; i < tiers.Count; i++)
                {
                    var comb = combinedLines[i];
                    var baseL = baseLines[i];
                    var kwhDiff = comb.KwhInTier - baseL.KwhInTier;
                    var costDiff = comb.CostExVatVnd - baseL.CostExVatVnd;
                    diffLines.Add(new TierCostLine(
                        comb.TierNumber,
                        comb.FromKwhInclusive,
                        comb.ToKwhExclusive,
                        kwhDiff,
                        comb.UnitPriceExVatVnd,
                        costDiff));
                }

                return (combinedCost - baseCost, diffLines);
            }

            case BillingCalculationMode.EvnProgressive:
            default:
                return EvaluateProgressive(tiers, pcKwh);
        }
    }

    private static (decimal TotalExVat, List<TierCostLine> Lines) EvaluateProgressive(
        IReadOnlyList<TariffTier> tiers,
        decimal totalKwh)
    {
        var lines = new List<TierCostLine>(tiers.Count);
        decimal totalCost = 0m;

        foreach (var tier in tiers)
        {
            decimal kwhInTier = 0m;
            if (totalKwh > tier.FromKwhInclusive)
            {
                var upper = tier.ToKwhExclusive.HasValue
                    ? Math.Min(totalKwh, tier.ToKwhExclusive.Value)
                    : totalKwh;
                kwhInTier = Math.Max(0m, upper - tier.FromKwhInclusive);
            }

            var cost = kwhInTier * tier.UnitPriceExVatVnd;
            totalCost += cost;
            lines.Add(new TierCostLine(
                tier.TierNumber,
                tier.FromKwhInclusive,
                tier.ToKwhExclusive,
                kwhInTier,
                tier.UnitPriceExVatVnd,
                cost));
        }

        return (totalCost, lines);
    }

    private static decimal ComputeSimpleAverageRate(IReadOnlyList<TariffTier> tiers) =>
        tiers.Count == 0 ? 0m : tiers.Average(t => t.UnitPriceExVatVnd);

    private static void MergeTierLines(List<TierCostLine> target, List<TierCostLine> additions)
    {
        foreach (var add in additions)
        {
            var idx = target.FindIndex(x =>
                x.TierNumber == add.TierNumber &&
                x.UnitPriceExVatVnd == add.UnitPriceExVatVnd);

            if (idx >= 0)
            {
                var existing = target[idx];
                target[idx] = existing with
                {
                    KwhInTier = existing.KwhInTier + add.KwhInTier,
                    CostExVatVnd = existing.CostExVatVnd + add.CostExVatVnd
                };
            }
            else
            {
                target.Add(add);
            }
        }
    }

    private static IReadOnlyList<DailyEnergySlice> ResolveDailySlices(BillingInput input)
    {
        if (input.DailyPcSlices is { Count: > 0 })
        {
            return input.DailyPcSlices.OrderBy(d => d.Date).ToList();
        }

        var start = input.CycleStartDate;
        var end = input.CycleEndDate >= start ? input.CycleEndDate : start;
        var totalDays = end.DayNumber - start.DayNumber + 1;

        var slices = new List<DailyEnergySlice>(totalDays);
        var perDay = totalDays > 0 ? input.TotalPcEnergyKwh / totalDays : input.TotalPcEnergyKwh;
        decimal allocated = 0m;

        for (var i = 0; i < totalDays; i++)
        {
            var date = start.AddDays(i);
            var kwh = i == totalDays - 1
                ? Math.Max(0m, input.TotalPcEnergyKwh - allocated)
                : perDay;
            allocated += kwh;
            slices.Add(new DailyEnergySlice(date, kwh));
        }

        return slices;
    }

    private static IReadOnlyList<DailyCostAttribution> ReconcileDailyCosts(
        BillingInput input,
        IReadOnlyList<ResolvedSubPeriod> subPeriods,
        IReadOnlyList<DailyEnergySlice> dailySlices,
        decimal targetTotalExVat,
        decimal targetTotalVat)
    {
        if (dailySlices.Count == 0)
        {
            return Array.Empty<DailyCostAttribution>();
        }

        var rawExVats = new decimal[dailySlices.Count];
        var rawVats = new decimal[dailySlices.Count];
        var cumPcPerSub = new decimal[subPeriods.Count];

        for (var i = 0; i < dailySlices.Count; i++)
        {
            var slice = dailySlices[i];
            var spIdx = FindSubPeriodIndex(subPeriods, slice.Date);
            var sp = subPeriods[spIdx];

            var prevCum = cumPcPerSub[spIdx];
            var nextCum = prevCum + Math.Max(0m, slice.PcEnergyKwh);
            cumPcPerSub[spIdx] = nextCum;

            var (costCurr, _) = EvaluateSubPeriodExVat(
                input.CalculationMode,
                sp.Schedule,
                sp.ProratedTiers,
                input.FixedRateVnd,
                sp.BaseEnergyKwh,
                nextCum);

            var (costPrev, _) = EvaluateSubPeriodExVat(
                input.CalculationMode,
                sp.Schedule,
                sp.ProratedTiers,
                input.FixedRateVnd,
                sp.BaseEnergyKwh,
                prevCum);

            var deltaEx = Math.Max(0m, costCurr - costPrev);
            rawExVats[i] = deltaEx;
            rawVats[i] = input.IncludeVat ? deltaEx * sp.Schedule.VatRate : 0m;
        }

        var reconciledEx = AllocateLargestRemainder(rawExVats, targetTotalExVat);
        var reconciledVat = AllocateLargestRemainder(rawVats, targetTotalVat);

        var result = new List<DailyCostAttribution>(dailySlices.Count);
        for (var i = 0; i < dailySlices.Count; i++)
        {
            var ex = reconciledEx[i];
            var vat = reconciledVat[i];
            result.Add(new DailyCostAttribution(
                dailySlices[i].Date,
                dailySlices[i].PcEnergyKwh,
                ex,
                vat,
                ex + vat));
        }

        return result;
    }

    private static int FindSubPeriodIndex(IReadOnlyList<ResolvedSubPeriod> subPeriods, DateOnly date)
    {
        for (var i = 0; i < subPeriods.Count; i++)
        {
            if (date >= subPeriods[i].StartDate && date <= subPeriods[i].EndDate)
            {
                return i;
            }
        }

        if (date < subPeriods[0].StartDate)
        {
            return 0;
        }

        return subPeriods.Count - 1;
    }

    /// <summary>
    /// Largest Remainder (Hamilton) apportionment guaranteeing integer VND daily sums
    /// match the rounded cycle total with zero drift.
    /// </summary>
    private static decimal[] AllocateLargestRemainder(decimal[] rawValues, decimal targetIntegerSum)
    {
        var n = rawValues.Length;
        var result = new decimal[n];
        if (n == 0)
        {
            return result;
        }

        var target = (long)Math.Round(targetIntegerSum, 0, MidpointRounding.AwayFromZero);
        if (target <= 0)
        {
            return result;
        }

        // Scale rawValues proportionally if daily raw sum differs from target (e.g. mid-cycle exact readings vs daily slices).
        var rawSum = rawValues.Sum();
        var scaled = new decimal[n];
        if (rawSum > 0m)
        {
            var scale = targetIntegerSum / rawSum;
            for (var i = 0; i < n; i++)
            {
                scaled[i] = rawValues[i] * scale;
            }
        }

        long floorSum = 0;
        var remainders = new (int Index, decimal Fraction)[n];
        for (var i = 0; i < n; i++)
        {
            var floorVal = (long)Math.Floor(scaled[i]);
            result[i] = floorVal;
            floorSum += floorVal;
            remainders[i] = (i, scaled[i] - floorVal);
        }

        var delta = target - floorSum;
        if (delta > 0)
        {
            var ordered = remainders
                .OrderByDescending(x => x.Fraction)
                .ThenBy(x => x.Index)
                .ToArray();

            for (var k = 0; k < delta; k++)
            {
                result[ordered[k % n].Index] += 1m;
            }
        }
        else if (delta < 0)
        {
            var ordered = remainders
                .OrderBy(x => x.Fraction)
                .ThenBy(x => x.Index)
                .ToArray();

            var toRemove = -delta;
            for (var k = 0; k < toRemove; k++)
            {
                var idx = ordered[k % n].Index;
                if (result[idx] > 0m)
                {
                    result[idx] -= 1m;
                }
            }
        }

        return result;
    }
}
