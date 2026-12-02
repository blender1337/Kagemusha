using System.Globalization;
using System.Windows;

namespace Kagemusha.Services;

public static class LocalizationService
{
    private static ResourceDictionary? _currentDict;

    public static string CurrentLanguage { get; private set; } = "ru";
    public static bool IsEnglish => string.Equals(CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);

    public static string ResolveLanguage(string? configured)
    {
        if (string.Equals(configured, "ru", StringComparison.OrdinalIgnoreCase)) return "ru";
        if (string.Equals(configured, "en", StringComparison.OrdinalIgnoreCase)) return "en";

        string iso = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        return string.Equals(iso, "ru", StringComparison.OrdinalIgnoreCase) ? "ru" : "en";
    }

    public static string Pick(string ru, string en) => IsEnglish ? en : ru;

    public static void ApplyLanguage(string? configured)
    {
        string resolved = ResolveLanguage(configured);
        CurrentLanguage = resolved;

        if (Application.Current == null)
        {
            return;
        }

        string uriPath = resolved == "en"
            ? "Resources/Strings.en.xaml"
            : "Resources/Strings.ru.xaml";

        var newDict = new ResourceDictionary
        {
            Source = new Uri(uriPath, UriKind.Relative)
        };

        var merged = Application.Current.Resources.MergedDictionaries;
        if (_currentDict != null)
        {
            merged.Remove(_currentDict);
        }

        foreach (ResourceDictionary old in merged.Where(d =>
                     d.Source != null &&
                     d.Source.OriginalString.Contains("Resources/Strings.", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            merged.Remove(old);
        }

        merged.Add(newDict);
        _currentDict = newDict;
    }
}
