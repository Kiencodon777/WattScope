using WattScope.Core.Enums;

namespace WattScope.Core.Models;

public sealed record RollupBucket(
    DateTimeOffset BucketStartUtc,
    double AvgWatts,
    double MinWatts,
    double MaxWatts,
    double EnergyWh,
    decimal CostVnd,
    string TariffVersionId,
    int SampleCount);

public sealed record AppEnergySample(
    DateTimeOffset TimestampUtc,
    string ProcessName,
    int Pid,
    double CpuPercent,
    double GpuPercent,
    double DiskBytesPerSec,
    double MemoryMb,
    double AttributedWatts,
    double EnergyWh);

public sealed record AppAttributionResult(
    DateTimeOffset TimestampUtc,
    double TotalPcAcWatts,
    IReadOnlyList<AppEnergySample> Apps,
    double SystemBackgroundWatts,
    double UnallocatedWatts);

public sealed record TimelineQuery(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    TimelineResolution Resolution,
    int MaxPoints = 2000);

public sealed record TimelineSeriesResult(
    IReadOnlyList<RollupBucket> Buckets,
    IReadOnlyList<EnergyGapRecord> Gaps,
    double TotalEnergyKwh,
    double AvgWatts,
    double PeakWatts,
    decimal EstimatedCostVnd);

public sealed record ExportRequest
{
    public ExportFormat Format { get; init; }
    public required string OutputPath { get; init; }
    public DateTimeOffset FromUtc { get; init; }
    public DateTimeOffset ToUtc { get; init; }
    public string Language { get; init; } = "vi-VN";
    public bool IncludeComponents { get; init; } = true;
    public bool IncludeApps { get; init; } = true;
    public bool IncludeBilling { get; init; } = true;
    public TariffSchedule? Schedule { get; init; }
}

public sealed record ForecastResult(
    decimal ProjectedMonthKwh,
    decimal ProjectedMonthCostIncVatVnd,
    decimal ProjectedYearKwh,
    decimal ProjectedYearCostIncVatVnd,
    int DaysElapsed,
    int DaysInCycle,
    string TrendSummary)
{
    public double ValidTelemetryHours { get; init; } = 0.0;
    public int ValidTelemetryDays { get; init; } = 0;
    public bool HasSufficientData { get; init; } = true;
    public DateOnly? EffectiveStartDate { get; init; } = null;
}

public sealed record SimulationScenario(
    string Name,
    double AdditionalOrDeltaWatts,
    double HoursPerDay,
    int DaysPerMonth,
    TariffSchedule Schedule,
    decimal BaseHouseholdKwh,
    bool IncludeVat = true);

public sealed record SimulationResult(
    decimal MonthlyKwhDelta,
    decimal MonthlyCostDeltaVnd,
    decimal AnnualKwhDelta,
    decimal AnnualCostDeltaVnd,
    decimal EffectiveMarginalRatePerKwhVnd);

public sealed record EnergyInsight(
    string Id,
    string TitleKey,
    string DescriptionKey,
    decimal EstimatedMonthlySavingsKwh,
    decimal EstimatedMonthlySavingsVnd,
    AlertSeverity Severity,
    string ActionNote,
    bool RequiresUserConfirmation = true);

public sealed record AlertNotification(
    string Id,
    AlertKind Kind,
    AlertSeverity Severity,
    string Title,
    string Message,
    DateTimeOffset TimestampUtc,
    string RuleKey);

public sealed record DatabaseIntegrityReport(
    bool Passed,
    string Detail,
    DateTimeOffset CheckedUtc,
    string? BackupRestoredPath = null);

public sealed record TelemetryCoverageSummary(
    double ValidActiveHours,
    int ValidActiveDays,
    DateOnly? FirstTelemetryDateInCycle);
