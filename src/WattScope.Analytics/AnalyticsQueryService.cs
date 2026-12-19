using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Interfaces;
using WattScope.Core.Models;

namespace WattScope.Analytics;

public sealed record PeriodAnalyticsReport(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    DateOnly CycleStartDate,
    DateOnly CycleEndDate,
    TimelineSeriesResult Timeline,
    IReadOnlyList<AppEnergySample> TopApps,
    BillingResult Billing,
    TimeSpan TotalGapDuration)
{
    public double ValidTelemetryHours { get; init; } = 0.0;
    public int ValidTelemetryDays { get; init; } = 0;
    public bool HasSufficientData { get; init; } = true;
    public DateOnly? FirstTelemetryDateInCycle { get; init; } = null;
}

public sealed class AnalyticsQueryService
{
    private readonly ITelemetryDatabase _database;
    private readonly IBillingEngine _billingEngine;
    private readonly TimeZoneInfo _vietnamTz = EvnReferenceSeeds.GetVietnamTimeZone();

    public AnalyticsQueryService(ITelemetryDatabase database, IBillingEngine billingEngine)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _billingEngine = billingEngine ?? throw new ArgumentNullException(nameof(billingEngine));
    }

    public async Task<PeriodAnalyticsReport> GetTodayReportAsync(
        AppSettings settings,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var localNow = TimeZoneInfo.ConvertTime(now, _vietnamTz);
        var today = DateOnly.FromDateTime(localNow.DateTime);
        var (fromUtc, toUtc) = GetLocalDayBoundsUtc(today, today);
        return await QueryRangeAsync(fromUtc, toUtc, today, today, settings, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeriodAnalyticsReport> GetMonthReportAsync(
        AppSettings settings,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var localNow = TimeZoneInfo.ConvertTime(now, _vietnamTz);
        var start = new DateOnly(localNow.Year, localNow.Month, 1);
        var end = start.AddMonths(1).AddDays(-1);
        var (fromUtc, toUtc) = GetLocalDayBoundsUtc(start, end);
        return await QueryRangeAsync(fromUtc, toUtc, start, end, settings, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeriodAnalyticsReport> GetYearReportAsync(
        AppSettings settings,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var localNow = TimeZoneInfo.ConvertTime(now, _vietnamTz);
        var start = new DateOnly(localNow.Year, 1, 1);
        var end = new DateOnly(localNow.Year, 12, 31);
        var (fromUtc, toUtc) = GetLocalDayBoundsUtc(start, end);
        return await QueryRangeAsync(fromUtc, toUtc, start, end, settings, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeriodAnalyticsReport> GetBillingCycleReportAsync(
        AppSettings settings,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var localNow = TimeZoneInfo.ConvertTime(now, _vietnamTz);
        var localDate = DateOnly.FromDateTime(localNow.DateTime);
        var (cycleStart, cycleEnd) = ResolveBillingCycleDates(localDate, settings.BillingCycleStartDay);
        var (fromUtc, toUtc) = GetLocalDayBoundsUtc(cycleStart, cycleEnd);
        return await QueryRangeAsync(fromUtc, toUtc, cycleStart, cycleEnd, settings, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeriodAnalyticsReport> GetCustomRangeReportAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        var startDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(fromUtc, _vietnamTz).DateTime);
        var endDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(toUtc, _vietnamTz).DateTime);
        if (endDate < startDate) endDate = startDate;
        return await QueryRangeAsync(fromUtc, toUtc, startDate, endDate, settings, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeriodAnalyticsReport> QueryRangeAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        DateOnly cycleStartDate,
        DateOnly cycleEndDate,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        var resolution = ChooseResolution(fromUtc, toUtc);
        var timeline = await _database.GetTimelineAsync(new TimelineQuery(fromUtc, toUtc, resolution, 2000), cancellationToken)
            .ConfigureAwait(false);

        // Fallback across tiers if preferred rollup tier hasn't run yet for recent samples
        if (timeline.Buckets.Count == 0 && resolution != TimelineResolution.Raw)
        {
            var rawFallback = await _database.GetTimelineAsync(new TimelineQuery(fromUtc, toUtc, TimelineResolution.Raw, 2000), cancellationToken)
                .ConfigureAwait(false);
            if (rawFallback.Buckets.Count > 0)
            {
                timeline = rawFallback;
            }
        }

        var topApps = await _database.GetTopAppsAsync(fromUtc, toUtc, 20, cancellationToken).ConfigureAwait(false);
        var tariff = await _database.GetActiveTariffAsync(cancellationToken).ConfigureAwait(false)
            ?? EvnReferenceSeeds.CreateDecision2892ReferenceSeed();

        var dailySlices = BuildDailySlicesFromBuckets(timeline.Buckets, cycleStartDate, cycleEndDate);
        var totalPcKwh = (decimal)Math.Max(0.0, timeline.TotalEnergyKwh);

        var billing = _billingEngine.CalculateCost(new BillingInput
        {
            CycleStartDate = cycleStartDate,
            CycleEndDate = cycleEndDate,
            TotalPcEnergyKwh = totalPcKwh,
            BaseHouseholdEnergyKwh = settings.BaseHouseholdMonthlyKwh,
            CalculationMode = settings.BillingMode,
            Schedule = tariff,
            FixedRateVnd = settings.FixedRateVnd,
            IncludeVat = settings.IncludeVat,
            DailyPcSlices = dailySlices
        });

        var totalGap = TimeSpan.Zero;
        foreach (var g in timeline.Gaps)
        {
            if (g.EndUtc > g.StartUtc)
            {
                totalGap += g.EndUtc - g.StartUtc;
            }
        }

        double validHours;
        int validDays;
        DateOnly? firstTelemetryDate;

        var dbCoverage = await _database
            .GetTelemetryCoverageAsync(fromUtc, toUtc, _vietnamTz, cancellationToken)
            .ConfigureAwait(false);

        if (dbCoverage is not null)
        {
            validHours = dbCoverage.ValidActiveHours;
            validDays = dbCoverage.ValidActiveDays;
            firstTelemetryDate = dbCoverage.FirstTelemetryDateInCycle;
        }
        else
        {
            var distinctDays = new SortedSet<DateOnly>();
            foreach (var b in timeline.Buckets)
            {
                if (b.SampleCount > 0)
                {
                    distinctDays.Add(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(b.BucketStartUtc, _vietnamTz).DateTime));
                }
            }

            firstTelemetryDate = distinctDays.Count > 0 ? distinctDays.Min : null;
            validDays = distinctDays.Count;
            validHours = EstimateActiveHoursFromBuckets(timeline.Buckets, resolution);
        }

        var hasSufficientData = validHours >= 24.0 || validDays >= 2;

        return new PeriodAnalyticsReport(
            fromUtc,
            toUtc,
            cycleStartDate,
            cycleEndDate,
            timeline,
            topApps,
            billing,
            totalGap)
        {
            ValidTelemetryHours = Math.Round(validHours, 2),
            ValidTelemetryDays = validDays,
            HasSufficientData = hasSufficientData,
            FirstTelemetryDateInCycle = firstTelemetryDate
        };
    }

    private static double EstimateActiveHoursFromBuckets(
        IReadOnlyList<RollupBucket> buckets,
        TimelineResolution resolution)
    {
        if (buckets.Count == 0)
        {
            return 0.0;
        }

        return resolution switch
        {
            TimelineResolution.Raw => buckets.Sum(b => Math.Max(0, b.SampleCount)) / 3600.0,
            TimelineResolution.Minute => buckets.Count / 60.0,
            TimelineResolution.Hour => buckets.Count,
            TimelineResolution.Day => buckets.Count * 24.0,
            _ => buckets.Count / 60.0
        };
    }

    public static (DateOnly Start, DateOnly End) ResolveBillingCycleDates(DateOnly referenceDate, int billingStartDay)
    {
        var day = Math.Clamp(billingStartDay, 1, 28);
        DateOnly start;
        if (referenceDate.Day >= day)
        {
            start = new DateOnly(referenceDate.Year, referenceDate.Month, day);
        }
        else
        {
            var prevMonth = referenceDate.AddMonths(-1);
            start = new DateOnly(prevMonth.Year, prevMonth.Month, day);
        }

        var end = start.AddMonths(1).AddDays(-1);
        return (start, end);
    }

    private (DateTimeOffset FromUtc, DateTimeOffset ToUtc) GetLocalDayBoundsUtc(DateOnly startDate, DateOnly endDate)
    {
        var startLocal = startDate.ToDateTime(TimeOnly.MinValue);
        var endLocal = endDate.AddDays(1).ToDateTime(TimeOnly.MinValue).AddTicks(-1);
        var fromUtc = new DateTimeOffset(startLocal, _vietnamTz.GetUtcOffset(startLocal)).ToUniversalTime();
        var toUtc = new DateTimeOffset(endLocal, _vietnamTz.GetUtcOffset(endLocal)).ToUniversalTime();
        return (fromUtc, toUtc);
    }

    private IReadOnlyList<DailyEnergySlice> BuildDailySlicesFromBuckets(
        IReadOnlyList<RollupBucket> buckets,
        DateOnly startDate,
        DateOnly endDate)
    {
        var map = new SortedDictionary<DateOnly, decimal>();
        for (var d = startDate; d <= endDate; d = d.AddDays(1))
        {
            map[d] = 0m;
        }

        foreach (var b in buckets)
        {
            var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(b.BucketStartUtc, _vietnamTz).DateTime);
            if (map.ContainsKey(localDate))
            {
                map[localDate] += (decimal)(b.EnergyWh / 1000.0);
            }
        }

        return map.Select(kvp => new DailyEnergySlice(kvp.Key, kvp.Value)).ToList();
    }

    private static TimelineResolution ChooseResolution(DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        var span = toUtc - fromUtc;
        if (span <= TimeSpan.FromHours(12)) return TimelineResolution.Raw;
        if (span <= TimeSpan.FromDays(7)) return TimelineResolution.Minute;
        if (span <= TimeSpan.FromDays(90)) return TimelineResolution.Hour;
        return TimelineResolution.Day;
    }
}
