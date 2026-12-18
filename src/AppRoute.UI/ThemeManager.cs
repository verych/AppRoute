using System.Windows;
using Microsoft.Win32;

namespace AppRoute.UI;

public enum AppThemePreference
{
    Auto = 0,
    Dark = 1,
    Light = 2
}

public static class ThemeManager
{
    private static readonly Uri DarkThemeUri = new("pack://application:,,,/AppRoute.UI;component/Themes/DarkTheme.xaml", UriKind.Absolute);
    private static readonly Uri LightThemeUri = new("pack://application:,,,/AppRoute.UI;component/Themes/LightTheme.xaml", UriKind.Absolute);

    private static ResourceDictionary? activeThemeDict;
    private static bool systemWatcherHooked;

    public static AppThemePreference CurrentPreference { get; private set; } = AppThemePreference.Auto;
    public static bool IsDarkEffective { get; private set; } = true;

    public static event Action<bool>? ThemeChanged;

    public static AppThemePreference ParsePreference(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return AppThemePreference.Auto;
        return raw.Trim().ToLowerInvariant() switch
        {
            "dark" => AppThemePreference.Dark,
            "light" => AppThemePreference.Light,
            _ => AppThemePreference.Auto
        };
    }

    public static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            if (val is int i) return i != 0;
            if (val is long l) return l != 0;
        }
        catch
        {
            // Fall back to Dark if registry is unavailable.
        }
        return false;
    }

    public static void Initialize(AppThemePreference preference)
    {
        if (!systemWatcherHooked)
        {
            systemWatcherHooked = true;
            SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChanged;
        }
        ApplyTheme(preference);
    }

    public static void Shutdown()
    {
        if (systemWatcherHooked)
        {
            systemWatcherHooked = false;
            try { SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged; } catch { }
        }
    }

    public static void ApplyTheme(AppThemePreference preference)
    {
        CurrentPreference = preference;
        var isLight = preference switch
        {
            AppThemePreference.Light => true,
            AppThemePreference.Dark => false,
            _ => IsSystemLightTheme()
        };
        var isDark = !isLight;
        IsDarkEffective = isDark;

        var app = System.Windows.Application.Current;
        if (app is not null)
        {
            var merged = app.Resources.MergedDictionaries;
            var newDict = new ResourceDictionary { Source = isDark ? DarkThemeUri : LightThemeUri };

            if (activeThemeDict is not null)
            {
                var idx = merged.IndexOf(activeThemeDict);
                if (idx >= 0)
                    merged[idx] = newDict;
                else
                    merged.Insert(0, newDict);
            }
            else
            {
                // Replace initial design-time DarkTheme dictionary if already declared in App.xaml.
                var existingIdx = -1;
                for (var i = 0; i < merged.Count; i++)
                {
                    var src = merged[i].Source?.OriginalString;
                    if (src is not null &&
                        (src.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
                         src.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)))
                    {
                        existingIdx = i;
                        break;
                    }
                }
                if (existingIdx >= 0)
                    merged[existingIdx] = newDict;
                else
                    merged.Insert(0, newDict);
            }

            activeThemeDict = newDict;

            foreach (Window win in app.Windows)
            {
                DarkTitleBarHelper.Apply(win, isDark);
            }
        }

        ThemeChanged?.Invoke(isDark);
    }

    private static void OnSystemUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (CurrentPreference != AppThemePreference.Auto) return;
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle))
            return;

        var app = System.Windows.Application.Current;
        if (app is null) return;
        app.Dispatcher.BeginInvoke(() =>
        {
            if (CurrentPreference == AppThemePreference.Auto)
                ApplyTheme(AppThemePreference.Auto);
        });
    }
}
