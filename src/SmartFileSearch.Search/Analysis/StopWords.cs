namespace SmartFileSearch.Search.Analysis;

public static class StopWords
{
    private static readonly Lazy<HashSet<string>> Russian = new(() => Load("ru"), LazyThreadSafetyMode.PublicationOnly);
    private static readonly Lazy<HashSet<string>> English = new(() => Load("en"), LazyThreadSafetyMode.PublicationOnly);

    internal static void Preload()
    {
        _ = Russian.Value;
        _ = English.Value;
    }

    /// <summary>Tests a normalized exact term for query-side removal.</summary>
    public static bool IsStopWord(string term, TokenLanguage language)
    {
        ArgumentNullException.ThrowIfNull(term);
        return language switch
        {
            TokenLanguage.Russian => Russian.Value.Contains(term),
            TokenLanguage.English => English.Value.Contains(term),
            _ => false
        };
    }

    private static HashSet<string> Load(string language)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "dictionaries", "stopwords", language + ".txt");
        using FileStream file = AnalysisDictionaries.OpenDictionaryFile(path);
        using var reader = new StreamReader(file);
        var words = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } word)
        {
            words.Add(word);
        }

        return words;
    }
}
