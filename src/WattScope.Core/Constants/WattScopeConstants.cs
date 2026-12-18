using System.Security.Cryptography;
using System.Text;
using WattScope.Core.Enums;
using WattScope.Core.Models;

namespace WattScope.Core.Constants;

public static class PipeConstants
{
    public const string TelemetryPipeName = "WattScope.Telemetry.v1";
    public const string BackgroundHostMutexName = @"Global\WattScope.BackgroundHost.Mutex";
    public const string WindowsServiceName = "WattScopeService";
    public const string WindowsServiceDisplayName = "WattScope PC Energy Monitor Service";
    public const int MaxServerInstances = 1;
    public const int ConnectTimeoutMs = 2000;
}

public static class WattScopePaths
{
    public const string PortableFlagFileName = "portable.flag";
    public const string DatabaseFileName = "wattscope.db";
    public const string SecretsFileName = "secrets.dat";
    public const string AppFolderName = "WattScope";

    public static bool IsPortableMode(string? baseDirectory = null)
    {
        var dir = baseDirectory ?? AppContext.BaseDirectory;
        return File.Exists(Path.Combine(dir, PortableFlagFileName));
    }

    public static string ResolveDataDirectory(string? explicitDataDir = null, bool preferProgramData = false, string? baseDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitDataDir))
        {
            return Path.GetFullPath(explicitDataDir);
        }

        var appBase = baseDirectory ?? AppContext.BaseDirectory;
        if (IsPortableMode(appBase))
        {
            return Path.Combine(appBase, "data");
        }

        var programDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            AppFolderName);

        if (preferProgramData || File.Exists(Path.Combine(programDataDir, DatabaseFileName)))
        {
            return programDataDir;
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppFolderName);
    }

    public static string ResolveDatabasePath(string? explicitDataDir = null, bool preferProgramData = false, string? baseDirectory = null) =>
        Path.Combine(ResolveDataDirectory(explicitDataDir, preferProgramData, baseDirectory), DatabaseFileName);

    public static string ResolveLogsDirectory(string? explicitDataDir = null, bool preferProgramData = false, string? baseDirectory = null) =>
        Path.Combine(ResolveDataDirectory(explicitDataDir, preferProgramData, baseDirectory), "logs");

    public static string ResolveBackupsDirectory(string? explicitDataDir = null, bool preferProgramData = false, string? baseDirectory = null) =>
        Path.Combine(ResolveDataDirectory(explicitDataDir, preferProgramData, baseDirectory), "backups");
}

public static class EvnReferenceSeeds
{
    public const string Decision2892VersionId = "EVN-2892-QD-BCT-2026-11-01";
    public const string VietnamTimeZoneId = "Asia/Ho_Chi_Minh";

    public static readonly string[] OfficialTariffUrls =
    [
        "https://baochinhphu.vn/chi-tiet-bieu-gia-ban-le-dien-moi-ap-dung-tu-ngay-1-11-2026-102261104104434646.htm",
        "https://www.evn.com.vn/vi-VN/news-l/Gia-dien-60-28",
        "https://cskh.evnspc.vn/TraCuu/ThongTinGiaDien",
        "https://www.evn.com.vn/d6/news/Bieu-gia-ban-le-dien-sinh-hoat-0-169-2905.aspx",
        "https://cskh.evnspc.vn/",
        "https://moit.gov.vn/",
        "https://chinhphu.vn/",
        "https://baochinhphu.vn/"
    ];

    public static TariffSchedule CreateDecision2892ReferenceSeed()
    {
        var tiers = new List<TariffTier>
        {
            new(1, 0m, 100m, 1901m),
            new(2, 100m, 200m, 2289m),
            new(3, 200m, 400m, 2894m),
            new(4, 400m, 700m, 3456m),
            new(5, 700m, null, 3844m)
        };

        var canonical = "EVN-2892-QD-BCT-2026-11-01|0-100:1901|100-200:2289|200-400:2894|400-700:3456|700+:3844|AVG:2159.9037|VAT:0.08";
        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();

        return new TariffSchedule
        {
            VersionId = Decision2892VersionId,
            SourceKind = TariffSourceKind.EmbeddedReferenceSeed,
            VerifiedFromOfficialWeb = false,
            EffectiveFromUtc = new DateTimeOffset(2026, 10, 31, 17, 0, 0, TimeSpan.Zero), // 2026-11-01 00:00:00 +07:00
            VatRate = 0.08m,
            Tiers = tiers,
            AverageReferenceRateVnd = 2159.9037m,
            SourceUrl = "embedded://evn/2892-qd-bct-2026-11-01",
            ContentSha256 = sha,
            FetchedUtc = new DateTimeOffset(2026, 10, 31, 17, 0, 0, TimeSpan.Zero),
            DecisionTitle = "Quyết định 2892/QĐ-BCT (Tham chiếu nội bộ — chờ xác minh trực tuyến)"
        };
    }

    public static TimeZoneInfo GetVietnamTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(VietnamTimeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time");
            }
            catch
            {
                return TimeZoneInfo.CreateCustomTimeZone(VietnamTimeZoneId, TimeSpan.FromHours(7), "Indochina Time", "Indochina Time");
            }
        }
    }
}
