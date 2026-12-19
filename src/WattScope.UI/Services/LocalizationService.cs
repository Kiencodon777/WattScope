using System.Collections;
using System.Globalization;
using System.IO;
using System.Resources;
using System.Windows;
using System.Windows.Baml2006;
using System.Windows.Markup;
using WattScope.Core.Enums;

namespace WattScope.UI.Services;

public sealed record LabeledOption<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

public sealed class LocalizationService
{
    private static bool _languageMetadataOverridden;
    private ResourceDictionary? _currentStringsDict;

    public string CurrentLanguage { get; private set; } = "vi-VN";
    public bool IsVietnamese => !CurrentLanguage.StartsWith("en", StringComparison.OrdinalIgnoreCase);

    public event EventHandler? LanguageChanged;

    public void SetLanguage(string language)
    {
        var normalized = language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "en-US" : "vi-VN";
        CurrentLanguage = normalized;

        var culture = CultureInfo.GetCultureInfo(normalized);
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;

        var xmlLang = XmlLanguage.GetLanguage(culture.IetfLanguageTag);
        if (!_languageMetadataOverridden)
        {
            try
            {
                FrameworkElement.LanguageProperty.OverrideMetadata(
                    typeof(FrameworkElement),
                    new FrameworkPropertyMetadata(xmlLang));
            }
            catch
            {
                // Metadata may already be overridden in test runs.
            }
            _languageMetadataOverridden = true;
        }

        var app = Application.Current;
        if (app is not null)
        {
            var uri = new Uri(
                normalized == "en-US"
                    ? "pack://application:,,,/WattScope;component/Resources/Strings.en-US.xaml"
                    : "pack://application:,,,/WattScope;component/Resources/Strings.vi-VN.xaml",
                UriKind.Absolute);

            var newDict = new ResourceDictionary { Source = uri };
            var merged = app.Resources.MergedDictionaries;
            if (_currentStringsDict is not null)
            {
                merged.Remove(_currentStringsDict);
            }

            // Also remove any App.xaml-preloaded Resources/Strings.*.xaml so switching languages overrides cleanly.
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                var src = merged[i].Source?.OriginalString;
                if (src is not null && src.Contains("Resources/Strings.", StringComparison.OrdinalIgnoreCase))
                {
                    merged.RemoveAt(i);
                }
            }

            merged.Add(newDict);
            _currentStringsDict = newDict;

            foreach (Window win in app.Windows)
            {
                win.Language = xmlLang;
            }
        }
        else
        {
            _currentStringsDict = TryLoadEmbeddedBamlDictionary(
                normalized == "en-US" ? "resources/strings.en-us.baml" : "resources/strings.vi-vn.baml");
        }

        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    private static ResourceDictionary? TryLoadEmbeddedBamlDictionary(string bamlKey)
    {
        try
        {
            var asm = typeof(LocalizationService).Assembly;
            using var resStream = asm.GetManifestResourceStream("WattScope.g.resources");
            if (resStream is null)
            {
                return null;
            }

            using var reader = new ResourceReader(resStream);
            foreach (DictionaryEntry entry in reader)
            {
                if (entry.Key is string key &&
                    string.Equals(key, bamlKey, StringComparison.OrdinalIgnoreCase) &&
                    entry.Value is Stream bamlStream)
                {
                    using var bamlReader = new Baml2006Reader(bamlStream);
                    return XamlReader.Load(bamlReader) as ResourceDictionary;
                }
            }
        }
        catch
        {
        }
        return null;
    }

    public string Get(string key, string? fallback = null)
    {
        if (_currentStringsDict is not null && _currentStringsDict.Contains(key) && _currentStringsDict[key] is string s)
        {
            return s;
        }

        var app = Application.Current;
        if (app is not null && app.TryFindResource(key) is string res)
        {
            return res;
        }

        return fallback ?? key;
    }

    public string LocalizeOperatingMode(OperatingMode mode) => IsVietnamese
        ? mode switch
        {
            OperatingMode.SoftwareEstimation => "Ước tính phần mềm (Cảm biến PC)",
            OperatingMode.HardwareMeasurement => "Đo qua ổ cắm thông minh",
            OperatingMode.HybridCalibration => "Hiệu chỉnh kết hợp (Smart Meter + PC)",
            _ => "Ước tính phần mềm"
        }
        : mode switch
        {
            OperatingMode.SoftwareEstimation => "Software Estimation (PC Sensors)",
            OperatingMode.HardwareMeasurement => "Smart Meter Direct Measurement",
            OperatingMode.HybridCalibration => "Hybrid Calibration",
            _ => "Software Estimation"
        };

    public string LocalizePsuTier(PsuEfficiencyTier tier) => IsVietnamese
        ? tier switch
        {
            PsuEfficiencyTier.Uncertified => "Chưa chuẩn 80 PLUS (~72% giả định)",
            PsuEfficiencyTier.Standard80Plus => "80 PLUS Chuẩn (~80%)",
            PsuEfficiencyTier.Bronze80Plus => "80 PLUS Bronze (~85%)",
            PsuEfficiencyTier.Silver80Plus => "80 PLUS Silver (~88%)",
            PsuEfficiencyTier.Gold80Plus => "80 PLUS Gold (~90%)",
            PsuEfficiencyTier.Platinum80Plus => "80 PLUS Platinum (~92%)",
            PsuEfficiencyTier.Titanium80Plus => "80 PLUS Titanium (~94%)",
            PsuEfficiencyTier.DirectTelemetry => "Cảm biến PSU trực tiếp",
            PsuEfficiencyTier.Calibrated => "Đã hiệu chỉnh theo ổ cắm",
            _ => "Chưa chuẩn 80 PLUS"
        }
        : tier switch
        {
            PsuEfficiencyTier.Uncertified => "Uncertified (~72% assumed)",
            PsuEfficiencyTier.Standard80Plus => "80 PLUS Standard (~80%)",
            PsuEfficiencyTier.Bronze80Plus => "80 PLUS Bronze (~85%)",
            PsuEfficiencyTier.Silver80Plus => "80 PLUS Silver (~88%)",
            PsuEfficiencyTier.Gold80Plus => "80 PLUS Gold (~90%)",
            PsuEfficiencyTier.Platinum80Plus => "80 PLUS Platinum (~92%)",
            PsuEfficiencyTier.Titanium80Plus => "80 PLUS Titanium (~94%)",
            PsuEfficiencyTier.DirectTelemetry => "Direct PSU Telemetry",
            PsuEfficiencyTier.Calibrated => "Calibrated Curve",
            _ => "Uncertified"
        };

    public string LocalizeTheme(ThemePreference theme) => IsVietnamese
        ? theme switch
        {
            ThemePreference.Dark => "Tối (Dark)",
            ThemePreference.Light => "Sáng (Light)",
            ThemePreference.System => "Theo hệ thống Windows",
            _ => "Tối"
        }
        : theme switch
        {
            ThemePreference.Dark => "Dark",
            ThemePreference.Light => "Light",
            ThemePreference.System => "System Theme",
            _ => "Dark"
        };

    public string LocalizeSamplingPolicy(SamplingPolicy policy) => IsVietnamese
        ? policy switch
        {
            SamplingPolicy.Ms500 => "Nhanh (0,5 giây)",
            SamplingPolicy.Sec1 => "Tiêu chuẩn (1 giây)",
            SamplingPolicy.Sec2 => "Tiết kiệm (2 giây)",
            SamplingPolicy.Sec5 => "Nhẹ nhàng (5 giây)",
            SamplingPolicy.Adaptive => "Tự động thích ứng",
            SamplingPolicy.LowPower => "Tiết kiệm pin tối đa",
            _ => "Tiêu chuẩn (1 giây)"
        }
        : policy switch
        {
            SamplingPolicy.Ms500 => "Fast (0.5 s)",
            SamplingPolicy.Sec1 => "Standard (1 s)",
            SamplingPolicy.Sec2 => "Balanced (2 s)",
            SamplingPolicy.Sec5 => "Light (5 s)",
            SamplingPolicy.Adaptive => "Adaptive",
            SamplingPolicy.LowPower => "Low Power",
            _ => "Standard (1 s)"
        };

    public string LocalizeSmartMeterProvider(SmartMeterProviderType provider) => IsVietnamese
        ? provider switch
        {
            SmartMeterProviderType.HomeAssistant => "Home Assistant",
            SmartMeterProviderType.MqttGeneric => "MQTT (Ổ cắm / Cảm biến chung)",
            SmartMeterProviderType.ShellyGen2 => "Shelly Plug Gen2 / Plus",
            SmartMeterProviderType.Tapo => "TP-Link Tapo (P110 / P115)",
            SmartMeterProviderType.EspHome => "ESPHome (HTTP API)",
            SmartMeterProviderType.UsbHidUps => "Bộ lưu điện USB UPS",
            SmartMeterProviderType.DigitalPsu => "Nguồn số (Corsair / USB PSU)",
            _ => "MQTT"
        }
        : provider switch
        {
            SmartMeterProviderType.HomeAssistant => "Home Assistant",
            SmartMeterProviderType.MqttGeneric => "Generic MQTT",
            SmartMeterProviderType.ShellyGen2 => "Shelly Gen2 / Plus",
            SmartMeterProviderType.Tapo => "TP-Link Tapo (P110 / P115)",
            SmartMeterProviderType.EspHome => "ESPHome (HTTP API)",
            SmartMeterProviderType.UsbHidUps => "USB HID UPS",
            SmartMeterProviderType.DigitalPsu => "Digital PSU (USB)",
            _ => "Generic MQTT"
        };

    public string LocalizePlugScope(SmartMeterPlugScope scope) => IsVietnamese
        ? scope switch
        {
            SmartMeterPlugScope.WholeSetupAc => "Toàn bộ góc máy (PC + Màn hình + Ngoài)",
            SmartMeterPlugScope.PcAcOnly => "Chỉ thùng máy PC",
            _ => "Toàn bộ góc máy"
        }
        : scope switch
        {
            SmartMeterPlugScope.WholeSetupAc => "Whole Desk Setup (PC + Monitors + External)",
            SmartMeterPlugScope.PcAcOnly => "PC Tower Only",
            _ => "Whole Desk Setup"
        };

    public string LocalizeBillingMode(BillingCalculationMode mode) => IsVietnamese
        ? mode switch
        {
            BillingCalculationMode.EvnProgressive => "EVN bậc thang (mặc định)",
            BillingCalculationMode.FixedRate => "Giá cố định (phòng trọ / thuê nhà)",
            BillingCalculationMode.HouseholdIncremental => "Chung hộ gia đình (cộng bậc thang)",
            BillingCalculationMode.AverageReference => "Đơn giá bình quân tham chiếu (Nâng cao)",
            _ => "EVN bậc thang"
        }
        : mode switch
        {
            BillingCalculationMode.EvnProgressive => "EVN Progressive Tiers",
            BillingCalculationMode.FixedRate => "Fixed Rate (Rental)",
            BillingCalculationMode.HouseholdIncremental => "Shared Household Incremental",
            BillingCalculationMode.AverageReference => "Average Reference Rate (Advanced)",
            _ => "EVN Progressive Tiers"
        };

    public string LocalizeExportFormat(ExportFormat format) => format switch
    {
        ExportFormat.Csv => "CSV (.csv)",
        ExportFormat.Json => "JSON (.json)",
        ExportFormat.ExcelXlsx => "Excel (.xlsx)",
        ExportFormat.Pdf => "PDF (.pdf)",
        _ => "CSV"
    };

    public string LocalizeGapReason(EnergyGapReason reason) => IsVietnamese
        ? reason switch
        {
            EnergyGapReason.SleepOrHibernate => "Máy ngủ / Ngủ đông",
            EnergyGapReason.ShutdownOrRestart => "Tắt máy / Khởi động lại",
            EnergyGapReason.CrashOrPowerLoss => "Mất điện / Tắt đột ngột",
            EnergyGapReason.SensorDisconnected => "Mất tín hiệu cảm biến",
            EnergyGapReason.SmartMeterOffline => "Ổ cắm thông minh ngoại tuyến",
            EnergyGapReason.MonitoringPaused => "Tạm dừng theo dõi",
            _ => "Thiếu dữ liệu"
        }
        : reason switch
        {
            EnergyGapReason.SleepOrHibernate => "Sleep / Hibernate",
            EnergyGapReason.ShutdownOrRestart => "Shutdown / Restart",
            EnergyGapReason.CrashOrPowerLoss => "Unexpected Shutdown",
            EnergyGapReason.SensorDisconnected => "Sensor Disconnected",
            EnergyGapReason.SmartMeterOffline => "Smart Meter Offline",
            EnergyGapReason.MonitoringPaused => "Monitoring Paused",
            _ => "Missing Telemetry"
        };

    public string LocalizeWorkloadTag(string tag) => IsVietnamese
        ? tag switch
        {
            "Idle" => "Nghỉ (Idle)",
            "Light" => "Tải nhẹ",
            "Work" => "Làm việc / Văn phòng",
            "Gaming" => "Chơi game 3D",
            "Render" => "Kết xuất / Tải nặng",
            "Custom" => "Tùy chỉnh",
            _ => tag
        }
        : tag;
}
