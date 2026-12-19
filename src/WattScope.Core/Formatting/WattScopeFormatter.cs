using System.Globalization;
using WattScope.Core.Constants;
using WattScope.Core.Enums;

namespace WattScope.Core.Formatting;

public static class WattScopeFormatter
{
    private static readonly CultureInfo ViCulture = CultureInfo.GetCultureInfo("vi-VN");
    private static readonly CultureInfo EnCulture = CultureInfo.GetCultureInfo("en-US");

    public static bool IsVietnamese(string? language) =>
        string.IsNullOrWhiteSpace(language) ||
        !language.StartsWith("en", StringComparison.OrdinalIgnoreCase);

    public static CultureInfo ResolveCulture(string? language) =>
        IsVietnamese(language) ? ViCulture : EnCulture;

    public static string FormatWatts(double watts, string language = "vi-VN")
    {
        var safe = double.IsFinite(watts) ? watts : 0.0;
        var culture = ResolveCulture(language);
        return $"{safe.ToString("N1", culture)} W";
    }

    public static string FormatKwh(double kwh, string language = "vi-VN")
    {
        var safe = double.IsFinite(kwh) ? kwh : 0.0;
        var culture = ResolveCulture(language);
        return $"{safe.ToString("N3", culture)} kWh";
    }

    public static string FormatVnd(double vnd, string language = "vi-VN")
    {
        var safe = double.IsFinite(vnd) ? vnd : 0.0;
        return FormatVnd((decimal)Math.Round(safe, 0, MidpointRounding.AwayFromZero), language);
    }

    public static string FormatVnd(decimal vnd, string language = "vi-VN")
    {
        var rounded = Math.Round(vnd, 0, MidpointRounding.AwayFromZero);
        var culture = ResolveCulture(language);
        return $"{rounded.ToString("#,##0", culture)} đ";
    }

    public static string FormatDate(DateTimeOffset dt, string language = "vi-VN")
    {
        var local = ToVietnamLocal(dt);
        return IsVietnamese(language)
            ? local.ToString("dd/MM/yyyy", ViCulture)
            : local.ToString("MM/dd/yyyy", EnCulture);
    }

    public static string FormatTime(DateTimeOffset dt, string language = "vi-VN")
    {
        var local = ToVietnamLocal(dt);
        return local.ToString("HH:mm", ResolveCulture(language));
    }

    public static string FormatDateTime(DateTimeOffset dt, string language = "vi-VN")
    {
        var local = ToVietnamLocal(dt);
        return IsVietnamese(language)
            ? local.ToString("dd/MM/yyyy HH:mm", ViCulture)
            : local.ToString("MM/dd/yyyy HH:mm", EnCulture);
    }

    public static string LocalizeMeasurementType(MeasurementType type, string language = "vi-VN")
    {
        var vi = IsVietnamese(language);
        return type switch
        {
            MeasurementType.ExternalMeasured => vi ? "Đo thực tế" : "External Measured",
            MeasurementType.HardwareReported => vi ? "Cảm biến phần cứng" : "Hardware Reported",
            MeasurementType.Estimated => vi ? "Ước tính" : "Estimated",
            MeasurementType.UserConfigured => vi ? "Ước tính" : "Estimated",
            MeasurementType.Unavailable => vi ? "Chưa xác định" : "Unavailable",
            _ => vi ? "Chưa xác định" : "Unknown"
        };
    }

    public static string LocalizePowerState(PowerStateKind state, string language = "vi-VN")
    {
        var vi = IsVietnamese(language);
        return state switch
        {
            PowerStateKind.Idle => vi ? "Đang nghỉ" : "Idle",
            PowerStateKind.BrowsingOrOffice => vi ? "Văn phòng & Web" : "Browsing & Office",
            PowerStateKind.GamingOr3D => vi ? "Chơi game 3D" : "Gaming / 3D",
            PowerStateKind.RenderingOrCompute => vi ? "Kết xuất / Tải nặng" : "Rendering / Compute",
            PowerStateKind.SleepOrStandby => vi ? "Ngủ / Chờ" : "Sleep / Standby",
            _ => vi ? "Chưa xác định" : "Unknown"
        };
    }

    private static DateTimeOffset ToVietnamLocal(DateTimeOffset dt) =>
        TimeZoneInfo.ConvertTime(dt, EvnReferenceSeeds.GetVietnamTimeZone());
}
