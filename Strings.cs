using System.Globalization;
using System.Windows;

namespace VideoCatcher;

// UI strings live in Strings/<language>.xaml. XAML reads them with DynamicResource, so switching languages applies
// at once; code reads them here. Text code already put on screen (a download's status, say) changes on its next
// update.
static class Strings
{
    static ResourceDictionary? _current;

    // language: "zh-CN", "en", or empty to follow the Windows display language (Chinese for zh-*, else English).
    public static void Apply(string language)
    {
        var resolved = language.Length > 0
            ? language
            : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? "zh-CN" : "en";
        var dictionary = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Strings/{resolved}.xaml"),
        };
        var merged = Application.Current.Resources.MergedDictionaries;
        if (_current is not null) merged.Remove(_current);
        merged.Add(dictionary);
        _current = dictionary;
    }

    public static string Get(string key) => (string)Application.Current.Resources[key];

    public static string Format(string key, params object[] args) => string.Format(Get(key), args);
}
