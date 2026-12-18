using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using WattScope.Core.Models;

namespace WattScope.TariffUpdater;

public sealed record TariffValidationResult(bool IsValid, string Reason);

/// <summary>
/// Fail-closed validator for EVN / Vietnamese electricity tariff schedules.
/// Rejects malformed, non-monotonic, out-of-range, unhashed, or invalid-date schedules.
/// </summary>
public static partial class TariffScheduleValidator
{
    public const decimal MinUnitPriceVnd = 500m;
    public const decimal MaxUnitPriceVnd = 15_000m;
    public const decimal MinVatRate = 0.00m;
    public const decimal MaxVatRate = 0.20m;
    public const int MinTierCount = 4;

    private static readonly DateTimeOffset MinValidEffectiveUtc = new(2010, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset MaxValidEffectiveUtc = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [GeneratedRegex("^[0-9a-fA-F]{64}$", RegexOptions.Compiled)]
    private static partial Regex Sha256HexRegex();

    public static TariffValidationResult Validate(TariffSchedule? schedule)
    {
        if (schedule is null)
        {
            return new TariffValidationResult(false, "Tariff schedule is null.");
        }

        if (string.IsNullOrWhiteSpace(schedule.VersionId))
        {
            return new TariffValidationResult(false, "VersionId is required.");
        }

        if (schedule.EffectiveFromUtc == default ||
            schedule.EffectiveFromUtc < MinValidEffectiveUtc ||
            schedule.EffectiveFromUtc > MaxValidEffectiveUtc)
        {
            return new TariffValidationResult(false, $"EffectiveFromUtc '{schedule.EffectiveFromUtc:O}' is outside valid bounds.");
        }

        if (schedule.VatRate < MinVatRate || schedule.VatRate > MaxVatRate)
        {
            return new TariffValidationResult(false, $"VatRate {schedule.VatRate} is outside [{MinVatRate}..{MaxVatRate}].");
        }

        if (string.IsNullOrWhiteSpace(schedule.ContentSha256) || !Sha256HexRegex().IsMatch(schedule.ContentSha256))
        {
            return new TariffValidationResult(false, "ContentSha256 must be a valid 64-hex-character SHA-256 digest.");
        }

        if (schedule.Tiers is null || schedule.Tiers.Count < MinTierCount)
        {
            return new TariffValidationResult(false, $"Tiers.Count must be >= {MinTierCount}.");
        }

        var tiers = schedule.Tiers.OrderBy(t => t.TierNumber).ToList();
        if (tiers[0].FromKwhInclusive != 0m)
        {
            return new TariffValidationResult(false, $"First tier must start at 0 kWh (found {tiers[0].FromKwhInclusive}).");
        }

        for (var i = 0; i < tiers.Count; i++)
        {
            var t = tiers[i];
            if (t.TierNumber != i + 1)
            {
                return new TariffValidationResult(false, $"Tier numbering must be contiguous 1..N (expected {i + 1}, got {t.TierNumber}).");
            }

            if (t.UnitPriceExVatVnd < MinUnitPriceVnd || t.UnitPriceExVatVnd > MaxUnitPriceVnd)
            {
                return new TariffValidationResult(false, $"Tier {t.TierNumber} rate {t.UnitPriceExVatVnd} VND is outside [{MinUnitPriceVnd}..{MaxUnitPriceVnd}].");
            }

            if (i < tiers.Count - 1)
            {
                if (!t.ToKwhExclusive.HasValue)
                {
                    return new TariffValidationResult(false, $"Non-final tier {t.TierNumber} must have an upper bound.");
                }

                if (t.ToKwhExclusive.Value <= t.FromKwhInclusive)
                {
                    return new TariffValidationResult(false, $"Tier {t.TierNumber} upper bound must exceed lower bound.");
                }

                if (tiers[i + 1].FromKwhInclusive != t.ToKwhExclusive.Value)
                {
                    return new TariffValidationResult(false, $"Tier {t.TierNumber + 1} threshold ({tiers[i + 1].FromKwhInclusive}) is not contiguous with tier {t.TierNumber} ({t.ToKwhExclusive.Value}).");
                }
            }
            else if (t.ToKwhExclusive.HasValue)
            {
                return new TariffValidationResult(false, "Top tier must be open-ended (ToKwhExclusive == null).");
            }
        }

        return new TariffValidationResult(true, "Valid tariff schedule.");
    }

    public static string ComputeCanonicalSha256(
        string versionId,
        IReadOnlyList<TariffTier> tiers,
        decimal? averageReferenceRateVnd,
        decimal vatRate)
    {
        var sb = new StringBuilder();
        sb.Append(versionId.Trim());
        foreach (var t in tiers.OrderBy(x => x.TierNumber))
        {
            sb.Append('|');
            sb.Append(t.FromKwhInclusive.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append('-');
            sb.Append(t.ToKwhExclusive.HasValue
                ? t.ToKwhExclusive.Value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)
                : "+");
            sb.Append(':');
            sb.Append(t.UnitPriceExVatVnd.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (averageReferenceRateVnd.HasValue)
        {
            sb.Append("|AVG:");
            sb.Append(averageReferenceRateVnd.Value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture));
        }

        sb.Append("|VAT:");
        sb.Append(vatRate.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture));

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
