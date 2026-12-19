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
    // "Bậc 1: Cho kWh từ 0 - 100 | 1.901", "Bậc 1: Cho kWh đến 100 | 1.901", or "Bậc 1 (0 - 100 kWh): 1.901 đ/kWh"
    [GeneratedRegex(
        @"B[aậ]c\s*(?<tier>[1-6])\b[^\d\n]{0,40}?(?:(?:(?<from>\d+)\s*(?:[-–]|đ[eế]n)\s*(?<to>\d+))|(?:đ[eế]n\s*(?<to>\d+)))[^\d\n]{0,30}?(?<price>\d{1,2}[.,]\d{3}|\d{4,5})",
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

    [GeneratedRegex(
        @"[""']?(?:oldGroup|newGroup)[""']?\s*:\s*[""'](?<group>[^""']*sinh\s*ho[ạa]t[^""']*)[""'](?<header>[\s\S]{0,6000}?)[""']?rows[""']?\s*:\s*\[(?<rows>[\s\S]{10,5000}?)\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EvnSpcGroupBlockRegex();

    [GeneratedRegex(
        @"[""']?newDesc[""']?\s*:\s*[""'](?<desc>[^""']+)[""'][\s\S]{0,300}?[""']?newPrice[""']?\s*:\s*[""']?(?<price>\d{1,2}[.,]\d{3}|\d{4,5})[""']?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EvnSpcRowRegex();

    [GeneratedRegex(@"b[aá]n\s+l[eẻ]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex RetailMarkerRegex();

    [GeneratedRegex(@"b[aá]n\s+l[eẻ]\s+[đd]i[eệ]n\s+(?:cho\s+)?sinh\s+ho[ạa]t", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex RetailResidentialMarkerRegex();

    [GeneratedRegex(@"(?:b[aá]n\s+bu[oô]n|cho\s+m[uụ]c\s+[đd][ií]ch\s+sinh\s+ho[ạa]t)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex WholesaleMarkerRegex();

    public static TariffSchedule? TryParseOfficialHtml(
        string html,
        string sourceUrl,
        DateTimeOffset fetchedUtc)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        // 1. Before stripping <script>, read-only scan for structured EVNSPC JS retail residential block
        //    (oldGroup/newGroup + rows[{newDesc, newPrice}]). Never executes scripts.
        var evnSpcRowsText = ExtractEvnSpcResidentialText(html);

        // 2. Strip scripts/styles and decode HTML entities without executing any code.
        var stripped = ScriptBlockRegex().Replace(html, " ");
        stripped = StyleBlockRegex().Replace(stripped, " ");
        stripped = HtmlTagRegex().Replace(stripped, " ");
        stripped = WebUtility.HtmlDecode(stripped);
        stripped = MultiSpaceRegex().Replace(stripped, " ");

        // Prioritize the extracted retail residential JS surface first; fall back to stripped HTML
        // only if the JS block did not yield enough valid tiers. First-match-wins (TryAdd) prevents
        // any secondary/wholesale/legacy tables later in the document from overwriting retail tiers.
        var tiersByNum = !string.IsNullOrWhiteSpace(evnSpcRowsText)
            ? ExtractTiersFromSurface(evnSpcRowsText)
            : new Dictionary<int, TariffTier>();

        if (tiersByNum.Count < TariffScheduleValidator.MinTierCount)
        {
            var hasRetailMarker = RetailMarkerRegex().IsMatch(stripped);
            var hasWholesaleMarker = WholesaleMarkerRegex().IsMatch(stripped);

            if (hasWholesaleMarker && !hasRetailMarker)
            {
                return null;
            }

            if (hasRetailMarker)
            {
                var retailMatch = RetailResidentialMarkerRegex().Match(stripped);
                if (!retailMatch.Success)
                {
                    retailMatch = RetailMarkerRegex().Match(stripped);
                }

                if (retailMatch.Success)
                {
                    tiersByNum = ExtractTiersFromSurface(stripped[retailMatch.Index..]);
                }
            }

            if (tiersByNum.Count < TariffScheduleValidator.MinTierCount)
            {
                var tierSearchSurface = string.IsNullOrWhiteSpace(evnSpcRowsText)
                    ? stripped
                    : $"{evnSpcRowsText}\n{stripped}";
                tiersByNum = ExtractTiersFromSurface(tierSearchSurface);
            }
        }

        if (tiersByNum.Count < TariffScheduleValidator.MinTierCount)
        {
            return null;
        }

        var orderedTiers = tiersByNum.Values.OrderBy(t => t.TierNumber).ToList();

        var metadataSurface = string.IsNullOrWhiteSpace(evnSpcRowsText)
            ? stripped
            : $"{stripped}\n{WebUtility.HtmlDecode(HtmlTagRegex().Replace(html, " "))}";

        var vatRate = 0.08m;
        var vatMatch = VatRegex().Match(metadataSurface);
        if (vatMatch.Success &&
            decimal.TryParse(vatMatch.Groups["vat"].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var vatPct))
        {
            vatRate = vatPct / 100m;
        }

        var effectiveUtc = new DateTimeOffset(fetchedUtc.Year, fetchedUtc.Month, fetchedUtc.Day, 0, 0, 0, TimeSpan.FromHours(7)).ToUniversalTime();
        var dateMatch = EffectiveDateRegex().Match(metadataSurface);
        if (dateMatch.Success &&
            int.TryParse(dateMatch.Groups["d"].Value, out var d) &&
            int.TryParse(dateMatch.Groups["m"].Value, out var m) &&
            int.TryParse(dateMatch.Groups["y"].Value, out var y) &&
            d is >= 1 and <= 31 && m is >= 1 and <= 12 && y is >= 2015 and <= 2100)
        {
            effectiveUtc = new DateTimeOffset(y, m, d, 0, 0, 0, TimeSpan.FromHours(7)).ToUniversalTime();
        }

        var decisionMatch = DecisionRegex().Match(metadataSurface);
        var decisionId = decisionMatch.Success
            ? decisionMatch.Groups["num"].Value.ToUpperInvariant()
            : $"EVN-WEB-{effectiveUtc.ToOffset(TimeSpan.FromHours(7)):yyyy-MM-dd}";

        var versionId = decisionMatch.Success
            ? $"EVN-{decisionId.Replace('/', '-')}-{effectiveUtc.ToOffset(TimeSpan.FromHours(7)):yyyy-MM-dd}"
            : decisionId;

        var sha256 = TariffScheduleValidator.ComputeCanonicalSha256(versionId, orderedTiers, null, vatRate);
        var host = Uri.TryCreate(sourceUrl, UriKind.Absolute, out var parsedUri) ? parsedUri.Host : sourceUrl;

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
                ? (host.Contains("evnspc", StringComparison.OrdinalIgnoreCase)
                    ? $"Quyết định {decisionId} (Đã xác minh EVNSPC)"
                    : $"Quyết định {decisionId}")
                : $"Biểu giá EVN xác minh từ {host}"
        };

        return TariffScheduleValidator.Validate(schedule).IsValid ? schedule : null;
    }

    private static Dictionary<int, TariffTier> ExtractTiersFromSurface(string tierSearchSurface)
    {
        var tiersByNum = new Dictionary<int, TariffTier>();

        foreach (Match match in BoundedTierRegex().Matches(tierSearchSurface))
        {
            if (!int.TryParse(match.Groups["tier"].Value, out var tierNum) ||
                !decimal.TryParse(match.Groups["to"].Value, out var rawTo) ||
                !TryParseVndRate(match.Groups["price"].Value, out var price))
            {
                continue;
            }

            decimal rawFrom = 0m;
            if (match.Groups["from"].Success && !decimal.TryParse(match.Groups["from"].Value, out rawFrom))
            {
                continue;
            }

            // EVN tables write "0 - 100", "101 - 200", "201 - 400", "401 - 700" (inclusive integer labels)
            // or "đến 100" for tier 1. Normalize inclusive lower bounds like 101 -> 100, 201 -> 200, 51 -> 50.
            var normalizedFrom = tierNum == 1 ? 0m : (rawFrom % 10m == 1m ? rawFrom - 1m : rawFrom);
            tiersByNum.TryAdd(tierNum, new TariffTier(tierNum, normalizedFrom, rawTo, price));
        }

        foreach (Match match in OpenTopTierRegex().Matches(tierSearchSurface))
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

            tiersByNum.TryAdd(tierNum, new TariffTier(tierNum, normalizedFrom, null, price));
        }

        return tiersByNum;
    }

    private static string ExtractEvnSpcResidentialText(string html)
    {
        var raw = ExtractEvnSpcResidentialTextCore(html);
        if (raw.TierCount == 5)
        {
            return raw.Text;
        }

        // If HTML entities encode the JS group names (e.g. "Gi&#225; b&#225;n l&#7867;..."),
        // decode entities for read-only regex text extraction without executing any scripts.
        var decodedHtml = WebUtility.HtmlDecode(html);
        if (!string.Equals(decodedHtml, html, StringComparison.Ordinal))
        {
            var decoded = ExtractEvnSpcResidentialTextCore(decodedHtml);
            if (decoded.TierCount == 5 || (raw.TierCount == 0 && decoded.TierCount > 0))
            {
                return decoded.Text;
            }
        }

        return raw.Text;
    }

    private static (string Text, int TierCount) ExtractEvnSpcResidentialTextCore(string html)
    {
        string? fallbackCandidate = null;
        var fallbackTierCount = 0;

        foreach (Match groupMatch in EvnSpcGroupBlockRegex().Matches(html))
        {
            var groupName = groupMatch.Groups["group"].Value;
            var headerTail = groupMatch.Groups["header"].Value;
            if (!IsRetailResidentialGroup(groupName, headerTail))
            {
                continue;
            }

            var groupLines = new List<string>();
            var rowsText = groupMatch.Groups["rows"].Value;
            foreach (Match rowMatch in EvnSpcRowRegex().Matches(rowsText))
            {
                var desc = WebUtility.HtmlDecode(rowMatch.Groups["desc"].Value).Trim();
                var price = WebUtility.HtmlDecode(rowMatch.Groups["price"].Value).Trim();
                if (!string.IsNullOrWhiteSpace(desc) && !string.IsNullOrWhiteSpace(price))
                {
                    groupLines.Add($"{desc} | {price}");
                }
            }

            if (groupLines.Count >= TariffScheduleValidator.MinTierCount)
            {
                var candidate = string.Join('\n', groupLines);
                var extractedTiers = ExtractTiersFromSurface(candidate);
                if (extractedTiers.Count == 5)
                {
                    return (candidate, 5);
                }

                if (extractedTiers.Count >= TariffScheduleValidator.MinTierCount && fallbackCandidate is null)
                {
                    fallbackCandidate = candidate;
                    fallbackTierCount = extractedTiers.Count;
                }
            }
        }

        return (fallbackCandidate ?? string.Empty, fallbackTierCount);
    }

    private static bool IsRetailResidentialGroup(string groupName, string headerTail)
    {
        var normalizedGroup = MultiSpaceRegex()
            .Replace(WebUtility.HtmlDecode(groupName).Replace('\r', ' ').Replace('\n', ' '), " ")
            .Trim();
        var normalizedHeader = MultiSpaceRegex()
            .Replace(WebUtility.HtmlDecode(headerTail).Replace('\r', ' ').Replace('\n', ' '), " ")
            .Trim();
        var combined = string.IsNullOrEmpty(normalizedHeader)
            ? normalizedGroup
            : $"{normalizedGroup} {normalizedHeader}";

        if (!combined.Contains("bán lẻ", StringComparison.OrdinalIgnoreCase) ||
            !combined.Contains("sinh hoạt", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !combined.Contains("bán buôn", StringComparison.OrdinalIgnoreCase) &&
               !combined.Contains("mục đích", StringComparison.OrdinalIgnoreCase) &&
               !combined.Contains("công tơ thẻ", StringComparison.OrdinalIgnoreCase) &&
               !combined.Contains("trả trước", StringComparison.OrdinalIgnoreCase);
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
