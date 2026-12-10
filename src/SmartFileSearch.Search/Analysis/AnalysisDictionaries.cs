using Lucene.Net.Analysis.Hunspell;

namespace SmartFileSearch.Search.Analysis;

internal static class AnalysisDictionaries
{
    private static readonly Lazy<Dictionary> Russian = new(() => Load("ru_RU"));
    private static readonly Lazy<Dictionary> English = new(() => Load("en_US"));

    public static Dictionary GetHunspell(TokenLanguage language) =>
        language == TokenLanguage.Russian ? Russian.Value : English.Value;

    private static Dictionary Load(string locale)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "dictionaries", "hunspell", locale);
        using FileStream affixes = File.OpenRead(Path.Combine(directory, locale + ".aff"));
        using FileStream words = File.OpenRead(Path.Combine(directory, locale + ".dic"));
        return new Dictionary(affixes, [words], ignoreCase: true);
    }
}
