using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using WattScope.Core.Enums;

namespace WattScope.UI.Services;

public sealed class ThemeService : IDisposable
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmSbtMainWindow = 2; // Mica
    private const int DwmSbtNone = 1;

    private ThemePreference _preference = ThemePreference.Dark;
    private bool _enableDwmBackdrop = true;
    private bool _reduceMotion;
    private bool _fullscreenReduced;
    private ResourceDictionary? _currentThemeDict;
    private bool _listeningSystem;

    public bool IsDarkActive { get; private set; } = true;
    public ThemePreference CurrentPreference => _preference;
    public bool EffectiveReduceMotion => _reduceMotion || _fullscreenReduced;
    public TimeSpan TransitionDuration => EffectiveReduceMotion ? TimeSpan.Zero : TimeSpan.FromMilliseconds(150);

    public bool EnableDwmBackdrop
    {
        get => _enableDwmBackdrop;
        set
        {
            if (_enableDwmBackdrop == value)
            {
                return;
            }
            _enableDwmBackdrop = value;
            ApplyBackdropToAllWindows();
        }
    }

    public event EventHandler? ThemeOrMotionChanged;

    public void Initialize(ThemePreference preference, bool reduceMotion, bool enableDwmBackdrop = true)
    {
        _preference = preference;
        _reduceMotion = reduceMotion;
        _enableDwmBackdrop = enableDwmBackdrop;

        if (!_listeningSystem)
        {
            SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
            _listeningSystem = true;
        }

        ApplyTheme();
    }

    public void SetThemePreference(ThemePreference preference)
    {
        if (_preference == preference && _currentThemeDict is not null)
        {
            return;
        }

        _preference = preference;
        ApplyTheme();
    }

    public void SetReduceMotion(bool reduceMotion)
    {
        if (_reduceMotion == reduceMotion)
        {
            return;
        }

        _reduceMotion = reduceMotion;
        ApplyBackdropToAllWindows();
        ThemeOrMotionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetFullscreenReduced(bool isFullscreenGame)
    {
        if (_fullscreenReduced == isFullscreenGame)
        {
            return;
        }

        _fullscreenReduced = isFullscreenGame;
        ApplyBackdropToAllWindows();
        ThemeOrMotionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyBackdrop(Window window)
    {
        try
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero)
                {
                    return;
                }

                int dark = IsDarkActive ? 1 : 0;
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

                int backdrop = (_enableDwmBackdrop && !EffectiveReduceMotion) ? DwmSbtMainWindow : DwmSbtNone;
                _ = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int));
            }
        }
        catch
        {
            // Safe fallback to solid/gradient canvas on Win 10 or systems without DWM backdrop.
        }
    }

    private void ApplyTheme()
    {
        bool useDark = _preference switch
        {
            ThemePreference.Dark => true,
            ThemePreference.Light => false,
            ThemePreference.System => !IsWindowsLightThemeEnabled(),
            _ => true
        };

        IsDarkActive = useDark;
        var uri = new Uri(
            useDark
                ? "pack://application:,,,/WattScope;component/Themes/Dark.xaml"
                : "pack://application:,,,/WattScope;component/Themes/Light.xaml",
            UriKind.Absolute);

        var app = Application.Current;
        if (app is not null)
        {
            var newDict = new ResourceDictionary { Source = uri };
            var merged = app.Resources.MergedDictionaries;
            if (_currentThemeDict is not null)
            {
                merged.Remove(_currentThemeDict);
            }

            // Also remove any App.xaml-preloaded Dark.xaml / Light.xaml so last-wins lookup never shadows the active theme.
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                var src = merged[i].Source?.OriginalString;
                if (src is not null &&
                    (src.Contains("Themes/Dark.xaml", StringComparison.OrdinalIgnoreCase) ||
                     src.Contains("Themes/Light.xaml", StringComparison.OrdinalIgnoreCase)))
                {
                    merged.RemoveAt(i);
                }
            }

            merged.Insert(0, newDict);
            _currentThemeDict = newDict;
        }

        ApplyBackdropToAllWindows();
        ThemeOrMotionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyBackdropToAllWindows()
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        foreach (Window win in app.Windows)
        {
            ApplyBackdrop(win);
        }
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_preference == ThemePreference.System &&
            e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            Application.Current?.Dispatcher.BeginInvoke((Action)ApplyTheme);
        }
    }

    public static bool IsWindowsLightThemeEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            if (val is int intVal)
            {
                return intVal != 0;
            }
        }
        catch
        {
        }

        return false;
    }

    public void Dispose()
    {
        if (_listeningSystem)
        {
            SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
            _listeningSystem = false;
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
