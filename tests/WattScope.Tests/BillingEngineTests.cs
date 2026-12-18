using WattScope.BillingEngine;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Models;
using Xunit;

namespace WattScope.Tests;

public sealed class BillingEngineTests
{
    private readonly VietnamBillingEngine _engine = new();
    private readonly TariffSchedule _evn2892 = EvnReferenceSeeds.CreateDecision2892ReferenceSeed();

    [Theory]
    [InlineData(1, false, 3_000)]
    [InlineData(10, false, 30_000)]
    [InlineData(100, false, 300_000)]
    [InlineData(1, true, 3_240)]
    [InlineData(10, true, 32_400)]
    [InlineData(100, true, 324_000)]
    public void FixedRate3000Vnd_WithAndWithoutVat_MatchesExactTotals(decimal kwh, bool includeVat, decimal expectedIncVat)
    {
        var result = _engine.CalculateCost(new BillingInput
        {
            CycleStartDate = new DateOnly(2026, 11, 1),
            CycleEndDate = new DateOnly(2026, 11, 30),
            TotalPcEnergyKwh = kwh,
            CalculationMode = BillingCalculationMode.FixedRate,
            Schedule = _evn2892,
            FixedRateVnd = 3000m,
            IncludeVat = includeVat
        });

        Assert.Equal(kwh * 3000m, result.TotalCostExVatVnd);
        Assert.Equal(expectedIncVat, result.TotalCostIncVatVnd);
        Assert.Equal(expectedIncVat - result.TotalCostExVatVnd, result.VatVnd);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(100, 190_100, 205_308)]
    [InlineData(200, 419_000, 452_520)]
    [InlineData(400, 997_800, 1_077_624)]
    [InlineData(700, 2_034_600, 2_197_368)]
    public void EvnDecision2892_StandardCheckpoints_MatchExactExVatAnd8PercentVat(
        decimal kwh,
        decimal expectedExVat,
        decimal expectedIncVat)
    {
        var result = _engine.CalculateCost(new BillingInput
        {
            CycleStartDate = new DateOnly(2026, 11, 1),
            CycleEndDate = new DateOnly(2026, 11, 30),
            TotalPcEnergyKwh = kwh,
            CalculationMode = BillingCalculationMode.EvnProgressive,
            Schedule = _evn2892,
            IncludeVat = true
        });

        Assert.Equal(expectedExVat, result.TotalCostExVatVnd);
        Assert.Equal(expectedIncVat, result.TotalCostIncVatVnd);
        Assert.Equal(expectedIncVat - expectedExVat, result.VatVnd);
    }

    [Theory]
    [InlineData(99.99, 190_081)]
    [InlineData(100.01, 190_123)]
    [InlineData(700.5, 2_036_522)]
    [InlineData(1000, 3_187_800)]
    public void EvnDecision2892_BoundaryAndTopTierValues_MatchAwayFromZeroRounding(
        decimal kwh,
        decimal expectedExVat)
    {
        // Exact analytical check:
        // 99.99 * 1901 = 190080.99 -> 190081
        // 100 * 1901 + 0.01 * 2289 = 190122.89 -> 190123
        // 2034600 + 0.5 * 3844 = 2036522
        // 2034600 + 300 * 3844 = 3187800
        var result = _engine.CalculateCost(new BillingInput
        {
            CycleStartDate = new DateOnly(2026, 11, 1),
            CycleEndDate = new DateOnly(2026, 11, 30),
            TotalPcEnergyKwh = kwh,
            CalculationMode = BillingCalculationMode.EvnProgressive,
            Schedule = _evn2892,
            IncludeVat = true
        });

        Assert.Equal(expectedExVat, result.TotalCostExVatVnd);
    }

    [Fact]
    public void Rounding_MidpointAwayFromZero_VerifiedOnHalfVnd()
    {
        // Rate = 1001 VND, kWh = 0.0005 -> raw = 0.5005; kWh = 0.5 / 1000 -> use 1m rate or 1.5m:
        // 1 kWh @ 2500.5 đ/kWh = 2500.5 -> AwayFromZero => 2501 (not 2500 ToEven)
        // 1 kWh @ 2501.5 đ/kWh = 2501.5 -> AwayFromZero => 2502
        var rEven = _engine.CalculateCost(new BillingInput
        {
            CycleStartDate = new DateOnly(2026, 11, 1),
            CycleEndDate = new DateOnly(2026, 11, 30),
            TotalPcEnergyKwh = 1m,
            CalculationMode = BillingCalculationMode.FixedRate,
            Schedule = _evn2892,
            FixedRateVnd = 2500.5m,
            IncludeVat = false
        });
        var rOdd = _engine.CalculateCost(new BillingInput
        {
            CycleStartDate = new DateOnly(2026, 11, 1),
            CycleEndDate = new DateOnly(2026, 11, 30),
            TotalPcEnergyKwh = 1m,
            CalculationMode = BillingCalculationMode.FixedRate,
            Schedule = _evn2892,
            FixedRateVnd = 2501.5m,
            IncludeVat = false
        });

        Assert.Equal(2501m, rEven.TotalCostExVatVnd);
        Assert.Equal(2502m, rOdd.TotalCostExVatVnd);
    }

    [Fact]
    public void MidCycleTariffVatAndTierCountChange_ProratesWidthsAndSplitsBaseEnergy()
    {
        // 30-day cycle (Nov 1 .. Nov 30), split evenly 15 days + 15 days:
        // Sub-period 1: old 6-tier schedule, VAT 10%
        // Sub-period 2: EVN 2892 5-tier schedule, VAT 8%
        var old6Tier = new TariffSchedule
        {
            VersionId = "OLD-6TIER-TEST",
            SourceKind = TariffSourceKind.OfficialWebVerified,
            VerifiedFromOfficialWeb = true,
            EffectiveFromUtc = new DateTimeOffset(2024, 10, 11, 0, 0, 0, TimeSpan.FromHours(7)),
            VatRate = 0.10m,
            Tiers =
            [
                new(1, 0m, 50m, 1800m),
                new(2, 50m, 100m, 1900m),
                new(3, 100m, 200m, 2200m),
                new(4, 200m, 300m, 2700m),
                new(5, 300m, 400m, 3100m),
                new(6, 400m, null, 3300m)
            ]
        };

        var start = new DateOnly(2026, 11, 1);
        var midEnd = new DateOnly(2026, 11, 15);
        var midStart = new DateOnly(2026, 11, 16);
        var end = new DateOnly(2026, 11, 30);

        // Total PC = 100 kWh, Base = 200 kWh.
        // Proportional split: 15/30 => each sub-period gets Base = 100 kWh, PC = 50 kWh; tier widths halved.
        // Sub1 (halved widths: 0-25 @1800, 25-50 @1900, 50-100 @2200, 100-150 @2700):
        //   Bill(Base+PC = 150) - Bill(Base = 100) = 50 * 2700 = 135,000 exVAT; VAT 10% = 13,500
        // Sub2 (halved widths: 0-50 @1901, 50-100 @2289, 100-200 @2894):
        //   Bill(Base+PC = 150) - Bill(Base = 100) = 50 * 2894 = 144,700 exVAT; VAT 8% = 11,576
        // Total exVAT = 279,700; Total VAT = 25,076; Total incVAT = 304,776.
        var result = _engine.CalculateCost(new BillingInput
        {
            CycleStartDate = start,
            CycleEndDate = end,
            TotalPcEnergyKwh = 100m,
            BaseHouseholdEnergyKwh = 200m,
            CalculationMode = BillingCalculationMode.HouseholdIncremental,
            Schedule = _evn2892,
            IncludeVat = true,
            MidCycleSubPeriods =
            [
                new TariffSubPeriod(start, midEnd, old6Tier),
                new TariffSubPeriod(midStart, end, _evn2892)
            ]
        });

        Assert.Equal(279_700m, result.TotalCostExVatVnd);
        Assert.Equal(25_076m, result.VatVnd);
        Assert.Equal(304_776m, result.TotalCostIncVatVnd);

        // Daily reconciliation must still sum cleanly to cycle totals with 0 VND drift
        Assert.Equal(30, result.DailyAttributions.Count);
        Assert.Equal(result.TotalCostExVatVnd, result.DailyAttributions.Sum(d => d.CostExVatVnd));
        Assert.Equal(result.VatVnd, result.DailyAttributions.Sum(d => d.VatVnd));
        Assert.Equal(result.TotalCostIncVatVnd, result.DailyAttributions.Sum(d => d.CostIncVatVnd));
    }

    [Fact]
    public void MidCycleExactSubPeriodReadings_RespectedOverProportionalSplit()
    {
        var start = new DateOnly(2026, 11, 1);
        var midEnd = new DateOnly(2026, 11, 15);
        var midStart = new DateOnly(2026, 11, 16);
        var end = new DateOnly(2026, 11, 30);

        // 15 days each -> prorated tier 1 width = 50 kWh in each sub-period.
        // Sub1 exact PC = 50 kWh @ 1901 = 95,050; Sub2 exact PC = 50 kWh @ 2000 = 100,000
        var secondTariff = _evn2892 with
        {
            VersionId = "TEST-V2",
            Tiers =
            [
                new(1, 0m, 100m, 2000m),
                new(2, 100m, 200m, 2500m),
                new(3, 200m, 400m, 3000m),
                new(4, 400m, 700m, 3500m),
                new(5, 700m, null, 4000m)
            ]
        };

        var result = _engine.CalculateCost(new BillingInput
        {
            CycleStartDate = start,
            CycleEndDate = end,
            TotalPcEnergyKwh = 100m,
            CalculationMode = BillingCalculationMode.EvnProgressive,
            Schedule = secondTariff,
            IncludeVat = false,
            MidCycleSubPeriods =
            [
                new TariffSubPeriod(start, midEnd, _evn2892, ExactPcEnergyKwh: 50m),
                new TariffSubPeriod(midStart, end, secondTariff, ExactPcEnergyKwh: 50m)
            ]
        });

        Assert.Equal(195_050m, result.TotalCostExVatVnd);
        Assert.Equal(195_050m, result.DailyAttributions.Sum(d => d.CostIncVatVnd));
    }

    [Fact]
    public void NonCalendarBillingCycle_IncludingFeb29LeapYear_ReconcilesAllDaysWithZeroDrift()
    {
        // Leap year cycle: 2024-02-15 -> 2024-03-14 (29 days including Feb 29)
        var start = new DateOnly(2024, 2, 15);
        var end = new DateOnly(2024, 3, 14);
        var slices = new List<DailyEnergySlice>();
        decimal totalKwh = 0m;

        for (var d = start; d <= end; d = d.AddDays(1))
        {
            // Asymmetric non-uniform usage peaking on Feb 29
            decimal kwh = d == new DateOnly(2024, 2, 29) ? 18.73m : 7.11m;
            slices.Add(new DailyEnergySlice(d, kwh));
            totalKwh += kwh;
        }

        var result = _engine.CalculateCost(new BillingInput
        {
            CycleStartDate = start,
            CycleEndDate = end,
            TotalPcEnergyKwh = totalKwh,
            BaseHouseholdEnergyKwh = 180m,
            CalculationMode = BillingCalculationMode.HouseholdIncremental,
            Schedule = _evn2892,
            IncludeVat = true,
            DailyPcSlices = slices
        });

        Assert.Contains(result.DailyAttributions, d => d.Date == new DateOnly(2024, 2, 29));
        Assert.Equal(29, result.DailyAttributions.Count);
        Assert.Equal(result.TotalCostExVatVnd, result.DailyAttributions.Sum(d => d.CostExVatVnd));
        Assert.Equal(result.VatVnd, result.DailyAttributions.Sum(d => d.VatVnd));
        Assert.Equal(result.TotalCostIncVatVnd, result.DailyAttributions.Sum(d => d.CostIncVatVnd));
    }

    [Fact]
    public void HouseholdIncremental_MatchesBillBasePlusPcMinusBillBase()
    {
        decimal baseKwh = 350m;
        decimal pcKwh = 120m;

        var combinedBill = _engine.CalculateCost(new BillingInput
        {
            CycleStartDate = new DateOnly(2026, 11, 1),
            CycleEndDate = new DateOnly(2026, 11, 30),
            TotalPcEnergyKwh = baseKwh + pcKwh,
            CalculationMode = BillingCalculationMode.EvnProgressive,
            Schedule = _evn2892,
            IncludeVat = false
        });

        var baseBill = _engine.CalculateCost(new BillingInput
        {
            CycleStartDate = new DateOnly(2026, 11, 1),
            CycleEndDate = new DateOnly(2026, 11, 30),
            TotalPcEnergyKwh = baseKwh,
            CalculationMode = BillingCalculationMode.EvnProgressive,
            Schedule = _evn2892,
            IncludeVat = false
        });

        var incremental = _engine.CalculateCost(new BillingInput
        {
            CycleStartDate = new DateOnly(2026, 11, 1),
            CycleEndDate = new DateOnly(2026, 11, 30),
            TotalPcEnergyKwh = pcKwh,
            BaseHouseholdEnergyKwh = baseKwh,
            CalculationMode = BillingCalculationMode.HouseholdIncremental,
            Schedule = _evn2892,
            IncludeVat = false
        });

        // 50 kWh in Tier 3 (2894) + 70 kWh in Tier 4 (3456) = 144,700 + 241,920 = 386,620
        Assert.Equal(combinedBill.TotalCostExVatVnd - baseBill.TotalCostExVatVnd, incremental.TotalCostExVatVnd);
        Assert.Equal(386_620m, incremental.TotalCostExVatVnd);
    }

    [Fact]
    public void LargestRemainderReconciliation_ZeroVndDriftAcrossDifficultFractionalSlices()
    {
        // Construct 31 uneven fractional slices crossing tier boundaries
        var start = new DateOnly(2026, 12, 1);
        var end = new DateOnly(2026, 12, 31);
        var slices = Enumerable.Range(0, 31)
            .Select(i => new DailyEnergySlice(start.AddDays(i), 3.333m + (i % 5) * 1.117m))
            .ToList();
        var totalKwh = slices.Sum(s => s.PcEnergyKwh);

        var result = _engine.CalculateCost(new BillingInput
        {
            CycleStartDate = start,
            CycleEndDate = end,
            TotalPcEnergyKwh = totalKwh,
            CalculationMode = BillingCalculationMode.EvnProgressive,
            Schedule = _evn2892,
            IncludeVat = true,
            DailyPcSlices = slices
        });

        Assert.Equal(result.TotalCostExVatVnd, result.DailyAttributions.Sum(d => d.CostExVatVnd));
        Assert.Equal(result.VatVnd, result.DailyAttributions.Sum(d => d.VatVnd));
        Assert.Equal(result.TotalCostIncVatVnd, result.DailyAttributions.Sum(d => d.CostIncVatVnd));
        Assert.All(result.DailyAttributions, d => Assert.Equal(d.CostExVatVnd + d.VatVnd, d.CostIncVatVnd));
    }
}
