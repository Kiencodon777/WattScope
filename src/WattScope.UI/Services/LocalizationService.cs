using System.Windows;

namespace WattScope.UI.Services;

public sealed class LocalizationService
{
    private ResourceDictionary? _currentStringsDict;

    public string CurrentLanguage { get; private set; } = "vi-VN";
    public bool IsVietnamese => !CurrentLanguage.StartsWith("en", StringComparison.OrdinalIgnoreCase);

    public event EventHandler? LanguageChanged;

    public void SetLanguage(string language)
    {
        var normalized = language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "en-US" : "vi-VN";
        CurrentLanguage = normalized;

        var uri = new Uri(
            normalized == "en-US"
                ? "pack://application:,,,/Resources/Strings.en-US.xaml"
                : "pack://application:,,,/Resources/Strings.vi-VN.xaml",
            UriKind.Absolute);

        var app = Application.Current;
        if (app is not null)
        {
            var newDict = new ResourceDictionary { Source = uri };
            var merged = app.Resources.MergedDictionaries;
            if (_currentStringsDict is not null)
            {
                merged.Remove(_currentStringsDict);
            }
            merged.Add(newDict);
            _currentStringsDict = newDict;
        }

        LanguageChanged?.Invoke(this, EventArgs.Empty);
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
}
