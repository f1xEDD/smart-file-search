namespace SmartFileSearch.Search.Analysis;

public static class StopWords
{
    private static readonly Lazy<HashSet<string>> Russian = new(() => Load("ru"));
    private static readonly Lazy<HashSet<string>> English = new(() => Load("en"));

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
        return File.ReadLines(path).ToHashSet(StringComparer.Ordinal);
    }
}
