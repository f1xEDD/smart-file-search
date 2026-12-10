using Lucene.Net.Analysis;
using Lucene.Net.Analysis.TokenAttributes;

namespace SmartFileSearch.Search.Analysis;

public static class TextAnalyzer
{
    private static readonly SearchAnalyzer Analyzer = new();

    /// <summary>Analyzes text with the same field rules used by the Lucene index.</summary>
    public static IReadOnlyList<AnalyzedToken> Analyze(string text, string field)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(field);

        using TokenStream stream = Analyzer.GetTokenStream(field, text);
        var term = stream.AddAttribute<ICharTermAttribute>();
        var offset = stream.AddAttribute<IOffsetAttribute>();
        var increment = stream.AddAttribute<IPositionIncrementAttribute>();
        var tokens = new List<AnalyzedToken>();
        int position = -1;
        stream.Reset();
        while (stream.IncrementToken())
        {
            position += increment.PositionIncrement;
            string value = term.ToString();
            tokens.Add(new AnalyzedToken(
                value, position, offset.StartOffset, offset.EndOffset, TokenText.GetLanguage(value)));
        }

        stream.End();
        return tokens;
    }
}
