namespace WattScope.Core.Localization;

public static class LocalizationKeys
{
    public const string AppTitle = "App.Title";
    public const string NavDashboard = "Nav.Dashboard";
    public const string NavComponents = "Nav.Components";
    public const string NavPowerFlow = "Nav.PowerFlow";
    public const string NavApplications = "Nav.Applications";
    public const string NavTimeline = "Nav.Timeline";
    public const string NavBilling = "Nav.Billing";
    public const string NavTariffManager = "Nav.TariffManager";
    public const string NavForecastSimulator = "Nav.ForecastSimulator";
    public const string NavSmartMeters = "Nav.SmartMeters";
    public const string NavCalibration = "Nav.Calibration";
    public const string NavInsights = "Nav.Insights";
    public const string NavBudgetsAlerts = "Nav.BudgetsAlerts";
    public const string NavDiagnostics = "Nav.Diagnostics";
    public const string NavSettings = "Nav.Settings";

    public const string MeasurementExternalMeasured = "Measurement.ExternalMeasured";
    public const string MeasurementHardwareReported = "Measurement.HardwareReported";
    public const string MeasurementEstimated = "Measurement.Estimated";
    public const string MeasurementUserConfigured = "Measurement.UserConfigured";
    public const string MeasurementUnavailable = "Measurement.Unavailable";

    public const string TariffReferenceSeedBadge = "Tariff.ReferenceSeedBadge";
    public const string TariffVerifiedBadge = "Tariff.VerifiedBadge";
    public const string PsuUncalibratedBanner = "Psu.UncalibratedBanner";
}

public static class LocalizationCatalog
{
    private static readonly Dictionary<string, string> ViVn = new(StringComparer.Ordinal)
    {
        [LocalizationKeys.AppTitle] = "WattScope – Giám Sát Điện Năng PC",
        [LocalizationKeys.NavDashboard] = "Tổng quan",
        [LocalizationKeys.NavComponents] = "Linh kiện",
        [LocalizationKeys.NavPowerFlow] = "Luồng công suất",
        [LocalizationKeys.NavApplications] = "Ứng dụng",
        [LocalizationKeys.NavTimeline] = "Biểu đồ lịch sử",
        [LocalizationKeys.NavBilling] = "Tiền điện & Hóa đơn",
        [LocalizationKeys.NavTariffManager] = "Biểu giá EVN",
        [LocalizationKeys.NavForecastSimulator] = "Dự báo & Mô phỏng",
        [LocalizationKeys.NavSmartMeters] = "Ổ cắm thông minh",
        [LocalizationKeys.NavCalibration] = "Hiệu chỉnh",
        [LocalizationKeys.NavInsights] = "Phân tích thông minh",
        [LocalizationKeys.NavBudgetsAlerts] = "Ngân sách & Cảnh báo",
        [LocalizationKeys.NavDiagnostics] = "Chẩn đoán cảm biến",
        [LocalizationKeys.NavSettings] = "Cài đặt",
        [LocalizationKeys.MeasurementExternalMeasured] = "Đo ngoài thực tế",
        [LocalizationKeys.MeasurementHardwareReported] = "Cảm biến phần cứng",
        [LocalizationKeys.MeasurementEstimated] = "Ước tính mô hình",
        [LocalizationKeys.MeasurementUserConfigured] = "Người dùng cấu hình",
        [LocalizationKeys.MeasurementUnavailable] = "Không khả dụng",
        [LocalizationKeys.TariffReferenceSeedBadge] = "Bản tham chiếu nội bộ — Chưa xác minh web (NOT VERIFIED)",
        [LocalizationKeys.TariffVerifiedBadge] = "Đã xác minh từ nguồn chính thức",
        [LocalizationKeys.PsuUncalibratedBanner] = "Đang dùng đường cong PSU mặc định (Generic 450W, giả định ~72%) chưa hiệu chỉnh"
    };

    private static readonly Dictionary<string, string> EnUs = new(StringComparer.Ordinal)
    {
        [LocalizationKeys.AppTitle] = "WattScope – PC Energy Monitor",
        [LocalizationKeys.NavDashboard] = "Dashboard",
        [LocalizationKeys.NavComponents] = "Components",
        [LocalizationKeys.NavPowerFlow] = "Power Flow",
        [LocalizationKeys.NavApplications] = "Applications",
        [LocalizationKeys.NavTimeline] = "Timeline",
        [LocalizationKeys.NavBilling] = "Billing & EVN Cost",
        [LocalizationKeys.NavTariffManager] = "Tariff Manager",
        [LocalizationKeys.NavForecastSimulator] = "Forecast & Simulator",
        [LocalizationKeys.NavSmartMeters] = "Smart Meters",
        [LocalizationKeys.NavCalibration] = "Calibration",
        [LocalizationKeys.NavInsights] = "Smart Insights",
        [LocalizationKeys.NavBudgetsAlerts] = "Budgets & Alerts",
        [LocalizationKeys.NavDiagnostics] = "Diagnostics",
        [LocalizationKeys.NavSettings] = "Settings",
        [LocalizationKeys.MeasurementExternalMeasured] = "External Measured",
        [LocalizationKeys.MeasurementHardwareReported] = "Hardware Reported",
        [LocalizationKeys.MeasurementEstimated] = "Estimated",
        [LocalizationKeys.MeasurementUserConfigured] = "User Configured",
        [LocalizationKeys.MeasurementUnavailable] = "Unavailable",
        [LocalizationKeys.TariffReferenceSeedBadge] = "Reference Seed — Live Web Verification Pending (NOT VERIFIED)",
        [LocalizationKeys.TariffVerifiedBadge] = "Verified from Official Source",
        [LocalizationKeys.PsuUncalibratedBanner] = "Using uncalibrated generic 450W (~72% efficiency) PSU curve assumption"
    };

    public static string Get(string key, string language = "vi-VN")
    {
        var map = language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? EnUs : ViVn;
        return map.TryGetValue(key, out var val) ? val : key;
    }

    public static IReadOnlyDictionary<string, string> GetAll(string language = "vi-VN") =>
        language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? EnUs : ViVn;
}
