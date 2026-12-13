using System.Globalization;
using System.Resources;
using SmartFileSearch.Application.Settings;

namespace SmartFileSearch.Desktop.Resources;

public sealed class LocalizedText(AppLanguage language)
{
    private static readonly ResourceManager Resources = new(
        "SmartFileSearch.Desktop.Resources.Strings", typeof(LocalizedText).Assembly);

    public CultureInfo Culture { get; } = CultureInfo.GetCultureInfo(language == AppLanguage.Ru ? "ru-RU" : "en-US");

    internal static AppLanguage ResolveSystemLanguage(CultureInfo culture) =>
        culture.TwoLetterISOLanguageName == "ru" ? AppLanguage.Ru : AppLanguage.En;

    public string this[string key] => Resources.GetString(key, Culture) ??
        throw new MissingManifestResourceException(key);

    public string Format(string key, params object[] arguments) => string.Format(Culture, this[key], arguments);
}
