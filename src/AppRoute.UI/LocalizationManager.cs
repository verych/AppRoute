using System.Windows;

namespace AppRoute.UI;

public enum AppLanguage
{
    En = 0,
    Ru = 1
}

public static class LocalizationManager
{
    private static readonly Uri EnUri = new("pack://application:,,,/AppRoute.UI;component/Localization/Strings.en.xaml", UriKind.Absolute);
    private static readonly Uri RuUri = new("pack://application:,,,/AppRoute.UI;component/Localization/Strings.ru.xaml", UriKind.Absolute);

    public static AppLanguage CurrentLanguage { get; private set; } = AppLanguage.En;
    public static bool IsRussian => CurrentLanguage == AppLanguage.Ru;

    public static event Action<AppLanguage>? LanguageChanged;

    public static AppLanguage ParseLanguage(string? value)
    {
        if (string.Equals(value, "Ru", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "ru-RU", StringComparison.OrdinalIgnoreCase))
            return AppLanguage.Ru;
        return AppLanguage.En;
    }

    public static void Initialize(AppLanguage language)
    {
        ApplyLanguage(language);
    }

    public static void ApplyLanguage(AppLanguage language)
    {
        CurrentLanguage = language;
        var targetUri = language == AppLanguage.Ru ? RuUri : EnUri;

        var app = System.Windows.Application.Current;
        if (app is not null)
        {
            var merged = app.Resources.MergedDictionaries;
            var existingIdx = -1;
            for (var i = 0; i < merged.Count; i++)
            {
                var src = merged[i].Source?.OriginalString;
                if (src is not null && src.Contains("Localization/Strings.", StringComparison.OrdinalIgnoreCase))
                {
                    existingIdx = i;
                    break;
                }
            }

            var newDict = new ResourceDictionary { Source = targetUri };
            if (existingIdx >= 0)
                merged[existingIdx] = newDict;
            else
                merged.Add(newDict);
        }

        LanguageChanged?.Invoke(language);
    }

    public static string Get(string key)
    {
        var app = System.Windows.Application.Current;
        if (app?.TryFindResource(key) is string found)
            return found;
        return key;
    }

    public static string Format(string key, params object[] args)
    {
        var template = Get(key);
        try
        {
            return string.Format(template, args);
        }
        catch
        {
            return template;
        }
    }
}
