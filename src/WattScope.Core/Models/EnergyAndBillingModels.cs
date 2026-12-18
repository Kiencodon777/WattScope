using WattScope.Core.Enums;

namespace WattScope.Core.Models;

public sealed record EnergyGapRecord(
    string Id,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    EnergyGapReason Reason,
    bool UnmeasuredEstimateFlag = false,
    string Note = "");

public sealed record EnergyDeltaResult(
    double DeltaKwh,
    double DeltaTimeSeconds,
    IntegrationMethod IntegrationMethod,
    EnergyGapRecord? GapRecord = null,
    bool CounterResetDetected = false);

public sealed record TariffTier(
    int TierNumber,
    decimal FromKwhInclusive,
    decimal? ToKwhExclusive,
    decimal UnitPriceExVatVnd);

public sealed record TariffSchedule
{
    public required string VersionId { get; init; }
    public TariffSourceKind SourceKind { get; init; }
    public bool VerifiedFromOfficialWeb { get; init; }
    public DateTimeOffset EffectiveFromUtc { get; init; }
    public decimal VatRate { get; init; }
    public required IReadOnlyList<TariffTier> Tiers { get; init; }
    public decimal? AverageReferenceRateVnd { get; init; }
    public string SourceUrl { get; init; } = string.Empty;
    public string ContentSha256 { get; init; } = string.Empty;
    public DateTimeOffset FetchedUtc { get; init; }
    public string DecisionTitle { get; init; } = string.Empty;
}

public sealed record TariffSubPeriod(
    DateOnly StartDateInclusive,
    DateOnly EndDateInclusive,
    TariffSchedule Schedule,
    decimal? ExactBaseEnergyKwh = null,
    decimal? ExactPcEnergyKwh = null);

public sealed record DailyEnergySlice(
    DateOnly Date,
    decimal PcEnergyKwh);

public sealed record BillingInput
{
    public DateOnly CycleStartDate { get; init; }
    public DateOnly CycleEndDate { get; init; }
    public decimal TotalPcEnergyKwh { get; init; }
    public decimal BaseHouseholdEnergyKwh { get; init; }
    public BillingCalculationMode CalculationMode { get; init; } = BillingCalculationMode.EvnProgressive;
    public required TariffSchedule Schedule { get; init; }
    public decimal FixedRateVnd { get; init; } = 3000m;
    public bool IncludeVat { get; init; } = true;
    public IReadOnlyList<DailyEnergySlice>? DailyPcSlices { get; init; }
    public IReadOnlyList<TariffSubPeriod>? MidCycleSubPeriods { get; init; }
}

public sealed record TierCostLine(
    int TierNumber,
    decimal FromKwhInclusive,
    decimal? ToKwhExclusive,
    decimal KwhInTier,
    decimal UnitPriceExVatVnd,
    decimal CostExVatVnd);

public sealed record DailyCostAttribution(
    DateOnly Date,
    decimal PcEnergyKwh,
    decimal CostExVatVnd,
    decimal VatVnd,
    decimal CostIncVatVnd);

public sealed record BillingResult
{
    public DateOnly CycleStartDate { get; init; }
    public DateOnly CycleEndDate { get; init; }
    public decimal TotalPcEnergyKwh { get; init; }
    public decimal BaseHouseholdEnergyKwh { get; init; }
    public decimal TotalCostExVatVnd { get; init; }
    public decimal VatVnd { get; init; }
    public decimal TotalCostIncVatVnd { get; init; }
    public IReadOnlyList<TierCostLine> TierBreakdown { get; init; } = Array.Empty<TierCostLine>();
    public IReadOnlyList<DailyCostAttribution> DailyAttributions { get; init; } = Array.Empty<DailyCostAttribution>();
    public BillingCalculationMode CalculationMode { get; init; }
    public string TariffVersionId { get; init; } = string.Empty;
}

public sealed record TariffUpdateOutcome(
    TariffUpdateStatus Status,
    TariffSchedule? Schedule,
    string SourceUrl,
    string Message,
    DateTimeOffset CheckedUtc);
