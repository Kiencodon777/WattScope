using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using WattScope.Core.Constants;
using WattScope.Core.Enums;
using WattScope.Core.Models;

namespace WattScope.TariffUpdater;

/// <summary>
/// Deterministic plain-text/HTML parser for Vietnamese official EVN / MOIT / ChinhPhu
/// residential progressive tariff pages. Never executes scripts or active content.
/// </summary>
public static partial class TariffHtmlParser
{
    [GeneratedRegex(@"<script\b[^>]*>[\s\S]*?</script>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ScriptBlockRegex();

    [GeneratedRegex(@"<style\b[^>]*>[\s\S]*?</style>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex StyleBlockRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"[ \t]+", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();

    // Matches e.g.:
    // "Bậc 1: Cho kWh từ 0 - 100 | 1.901" or "Bậc 1 (0 - 100 kWh): 1.901 đ/kWh"
    [GeneratedRegex(
        @"B[aậ]c\s*(?<tier>[1-6])\b[^\d\n]{0,40}?(?<from>\d+)\s*(?:[-–]|đ[eế]n)\s*(?<to>\d+)[^\d\n]{0,30}?(?<price>\d{1,2}[.,]\d{3}|\d{4,5})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BoundedTierRegex();

    // Matches open top tier e.g.:
    // "Bậc 5: Cho kWh từ 701 trở lên: 3.844" or "Bậc 5 (> 700 kWh): 3.844"
    [GeneratedRegex(
        @"B[aậ]c\s*(?<tier>[4-6])\b[^\d\n]{0,40}?(?:t[ừu]\s*(?<from>\d+)\s*(?:kWh\s*)?tr[ởo]\s*l[eê]n|>\s*(?<gt>\d+))[^\d\n]{0,30}?(?<price>\d{1,2}[.,]\d{3}|\d{4,5})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex OpenTopTierRegex();

    [GeneratedRegex(@"(?:VAT|thu[eế]\s*GTGT)[^\d]{0,20}(?<vat>\d{1,2}(?:[.,]\d+)?)\s*%", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex VatRegex();

    [GeneratedRegex(@"(?:[aá]p\s*d[uụ]ng\s*t[ừu]|hi[eệ]u\s*l[ựư]c\s*t[ừu]|t[ừu]\s*ng[aà]y)\s*(?<d>\d{1,2})/(?<m>\d{1,2})/(?<y>\d{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EffectiveDateRegex();

    [GeneratedRegex(@"(?<num>\d{1,5}/Q[ĐD]-BCT)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DecisionRegex();

    public static TariffSchedule? TryParseOfficialHtml(
        string html,
        string sourceUrl,
        DateTimeOffset fetchedUtc)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        // Strip scripts/styles and decode HTML entities without executing any code.
        var stripped = ScriptBlockRegex().Replace(html, " ");
        stripped = StyleBlockRegex().Replace(stripped, " ");
        stripped = HtmlTagRegex().Replace(stripped, " ");
        stripped = WebUtility.HtmlDecode(stripped);
        stripped = MultiSpaceRegex().Replace(stripped, " ");

        var tiersByNum = new Dictionary<int, TariffTier>();

        foreach (Match match in BoundedTierRegex().Matches(stripped))
        {
            if (!int.TryParse(match.Groups["tier"].Value, out var tierNum) ||
                !decimal.TryParse(match.Groups["from"].Value, out var rawFrom) ||
                !decimal.TryParse(match.Groups["to"].Value, out var rawTo) ||
                !TryParseVndRate(match.Groups["price"].Value, out var price))
            {
                continue;
            }

            // EVN tables write "0 - 100", "101 - 200", "201 - 400", "401 - 700" (inclusive integer labels).
            // Normalize inclusive lower bounds like 101 -> 100, 201 -> 200, 51 -> 50 so boundaries are contiguous.
            var normalizedFrom = tierNum == 1 ? 0m : (rawFrom % 10m == 1m ? rawFrom - 1m : rawFrom);
            tiersByNum[tierNum] = new TariffTier(tierNum, normalizedFrom, rawTo, price);
        }

        foreach (Match match in OpenTopTierRegex().Matches(stripped))
        {
            if (!int.TryParse(match.Groups["tier"].Value, out var tierNum) ||
                !TryParseVndRate(match.Groups["price"].Value, out var price))
            {
                continue;
            }

            decimal normalizedFrom;
            if (match.Groups["from"].Success && decimal.TryParse(match.Groups["from"].Value, out var fromVal))
            {
                normalizedFrom = fromVal % 10m == 1m ? fromVal - 1m : fromVal;
            }
            else if (match.Groups["gt"].Success && decimal.TryParse(match.Groups["gt"].Value, out var gtVal))
            {
                normalizedFrom = gtVal;
            }
            else
            {
                continue;
            }

            tiersByNum[tierNum] = new TariffTier(tierNum, normalizedFrom, null, price);
        }

        if (tiersByNum.Count < TariffScheduleValidator.MinTierCount)
        {
            return null;
        }

        var orderedTiers = tiersByNum.Values.OrderBy(t => t.TierNumber).ToList();

        var vatRate = 0.08m;
        var vatMatch = VatRegex().Match(stripped);
        if (vatMatch.Success &&
            decimal.TryParse(vatMatch.Groups["vat"].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var vatPct))
        {
            vatRate = vatPct / 100m;
        }

        var effectiveUtc = new DateTimeOffset(fetchedUtc.Year, fetchedUtc.Month, fetchedUtc.Day, 0, 0, 0, TimeSpan.FromHours(7)).ToUniversalTime();
        var dateMatch = EffectiveDateRegex().Match(stripped);
        if (dateMatch.Success &&
            int.TryParse(dateMatch.Groups["d"].Value, out var d) &&
            int.TryParse(dateMatch.Groups["m"].Value, out var m) &&
            int.TryParse(dateMatch.Groups["y"].Value, out var y) &&
            d is >= 1 and <= 31 && m is >= 1 and <= 12 && y is >= 2015 and <= 2100)
        {
            effectiveUtc = new DateTimeOffset(y, m, d, 0, 0, 0, TimeSpan.FromHours(7)).ToUniversalTime();
        }

        var decisionMatch = DecisionRegex().Match(stripped);
        var decisionId = decisionMatch.Success
            ? decisionMatch.Groups["num"].Value.ToUpperInvariant()
            : $"EVN-WEB-{effectiveUtc.ToOffset(TimeSpan.FromHours(7)):yyyy-MM-dd}";

        var versionId = decisionMatch.Success
            ? $"EVN-{decisionId.Replace('/', '-')}-{effectiveUtc.ToOffset(TimeSpan.FromHours(7)):yyyy-MM-dd}"
            : decisionId;

        var sha256 = TariffScheduleValidator.ComputeCanonicalSha256(versionId, orderedTiers, null, vatRate);

        var schedule = new TariffSchedule
        {
            VersionId = versionId,
            SourceKind = TariffSourceKind.OfficialWebVerified,
            VerifiedFromOfficialWeb = true,
            EffectiveFromUtc = effectiveUtc,
            VatRate = vatRate,
            Tiers = orderedTiers,
            AverageReferenceRateVnd = null,
            SourceUrl = sourceUrl,
            ContentSha256 = sha256,
            FetchedUtc = fetchedUtc,
            DecisionTitle = decisionMatch.Success
                ? $"Quyết định {decisionId}"
                : $"Biểu giá EVN xác minh từ {new Uri(sourceUrl).Host}"
        };

        return TariffScheduleValidator.Validate(schedule).IsValid ? schedule : null;
    }

    private static bool TryParseVndRate(string raw, out decimal rate)
    {
        rate = 0m;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        // Vietnamese prices like "1.901" or "2,289" represent integer 1901 / 2289 VND/kWh.
        var digitsOnly = raw.Replace(".", string.Empty, StringComparison.Ordinal)
                            .Replace(",", string.Empty, StringComparison.Ordinal)
                            .Trim();

        return decimal.TryParse(digitsOnly, NumberStyles.Integer, CultureInfo.InvariantCulture, out rate) &&
               rate >= TariffScheduleValidator.MinUnitPriceVnd &&
               rate <= TariffScheduleValidator.MaxUnitPriceVnd;
    }
}
