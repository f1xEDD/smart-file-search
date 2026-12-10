using SmartFileSearch.Search.Analysis;

namespace SmartFileSearch.Search.Query;

internal static class QueryStopWords
{
    private static readonly Lazy<HashSet<string>> Russian = new(() => Lemmas(
        // The bundled analyzer can return different lemmas for the past and future of произойти.
        "быть был была было были будет будут есть являться является происходит произойдёт произошёл произошла произошло произошли " +
        "случается случится " +
        "делать сделать что как если почему когда где зачем ли"));
    private static readonly Lazy<HashSet<string>> English = new(() => Lemmas(
        "be is are was were been will would do does did happen happens happened what how why when where if"));

    public static bool Contains(AnalyzedToken token)
    {
        if (StopWords.IsStopWord(token.Term, token.Language))
        {
            return true;
        }

        var lemmas = token.Language switch
        {
            TokenLanguage.Russian => Russian.Value,
            TokenLanguage.English => English.Value,
            _ => null
        };
        return token.Kind == TokenKind.Word && lemmas is not null &&
            TextAnalyzer.Analyze(token.Term, SearchFields.Lemma).Any(lemma => lemmas.Contains(lemma.Term));
    }

    private static HashSet<string> Lemmas(string text) =>
        TextAnalyzer.Analyze(text, SearchFields.Lemma).Select(token => token.Term).ToHashSet(StringComparer.Ordinal);
}
