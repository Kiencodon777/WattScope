using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using WattScope.Core.Enums;
using WattScope.Core.Formatting;

namespace WattScope.UI.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        if (string.Equals(parameter as string, "Invert", StringComparison.OrdinalIgnoreCase))
        {
            flag = !flag;
        }
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility v && v == Visibility.Visible;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool hasVal = value is not null && (value is not string s || !string.IsNullOrWhiteSpace(s));
        if (string.Equals(parameter as string, "Invert", StringComparison.OrdinalIgnoreCase))
        {
            hasVal = !hasVal;
        }
        return hasVal ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class MeasurementTypeToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush FallbackExternal = Freeze(Color.FromRgb(5, 150, 105));
    private static readonly SolidColorBrush FallbackHardware = Freeze(Color.FromRgb(37, 99, 235));
    private static readonly SolidColorBrush FallbackEstimated = Freeze(Color.FromRgb(180, 83, 9));
    private static readonly SolidColorBrush FallbackConfigured = Freeze(Color.FromRgb(124, 58, 237));
    private static readonly SolidColorBrush FallbackUnavailable = Freeze(Color.FromRgb(220, 38, 38));

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var (key, fallback) = value is MeasurementType mt ? mt switch
        {
            MeasurementType.ExternalMeasured => ("AccentTextBrush", FallbackExternal),
            MeasurementType.HardwareReported => ("InfoBrush", FallbackHardware),
            MeasurementType.Estimated => ("WarningTextBrush", FallbackEstimated),
            MeasurementType.UserConfigured => ("AccentVioletBrush", FallbackConfigured),
            _ => ("DangerBrush", FallbackUnavailable)
        } : ("WarningTextBrush", FallbackEstimated);

        if (Application.Current?.TryFindResource(key) is Brush themeBrush)
        {
            return themeBrush;
        }
        return fallback;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class AlertSeverityToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush FallbackCritical = Freeze(Color.FromRgb(220, 38, 38));
    private static readonly SolidColorBrush FallbackWarning = Freeze(Color.FromRgb(180, 83, 9));
    private static readonly SolidColorBrush FallbackInfo = Freeze(Color.FromRgb(5, 150, 105));

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var (key, fallback) = value is AlertSeverity sev ? sev switch
        {
            AlertSeverity.Critical => ("DangerBrush", FallbackCritical),
            AlertSeverity.Warning => ("WarningTextBrush", FallbackWarning),
            _ => ("AccentTextBrush", FallbackInfo)
        } : ("AccentTextBrush", FallbackInfo);

        if (Application.Current?.TryFindResource(key) is Brush themeBrush)
        {
            return themeBrush;
        }
        return fallback;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class NullableWattsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is double w && double.IsFinite(w))
        {
            var lang = CultureInfo.CurrentUICulture.Name;
            return WattScopeFormatter.FormatWatts(w, lang);
        }
        return "—";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class VndFormatConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var lang = CultureInfo.CurrentUICulture.Name;
        return value switch
        {
            decimal d => WattScopeFormatter.FormatVnd(d, lang),
            double dbl => WattScopeFormatter.FormatVnd(dbl, lang),
            _ => "0 đ"
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class KwhFormatConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var lang = CultureInfo.CurrentUICulture.Name;
        return value switch
        {
            decimal d => WattScopeFormatter.FormatKwh((double)d, lang),
            double dbl => WattScopeFormatter.FormatKwh(dbl, lang),
            _ => "0 kWh"
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class DateTimeLocalConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var lang = CultureInfo.CurrentUICulture.Name;
        return value switch
        {
            DateTimeOffset dto => WattScopeFormatter.FormatDateTime(dto, lang),
            DateOnly d => WattScopeFormatter.FormatDate(new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7)), lang),
            _ => "—"
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class EnumMatchConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is null || parameter is null)
        {
            return false;
        }
        return string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class BoolInvertConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b && !b;
}
