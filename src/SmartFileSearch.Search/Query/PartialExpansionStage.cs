using System.Text;
using Lucene.Net.Index;
using Lucene.Net.Search;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Search.Analysis;

namespace SmartFileSearch.Search.Query;

internal sealed class PartialExpansionStage(SearchOptions options) : QueryExpansionStage
{
    private const int MaxGrams = 12;

    public override int Order => 4;

    protected override IEnumerable<QueryExpansion> GetExpansions(
        ExpansionContext context, Concept concept, CancellationToken cancellationToken) =>
        concept.Kind == ConceptKind.Term
            ? TextAnalyzer.Analyze(concept.Original, SearchFields.Exact).DistinctBy(token => token.Position)
                .Select(token => token.Term).Distinct(StringComparer.Ordinal)
                .Where(word => word.EnumerateRunes().Count() >= 6)
                .Select(term => new QueryExpansion(term, MatchKind.Partial, options.PartialWeight))
            : [];

    internal static BooleanQuery? BuildWordQuery(string word)
    {
        // The index analyzer emits grams by position and then length. Keep that order when sampling.
        var grams = TextAnalyzer.Analyze(word, SearchFields.Ngram)
            .Select(token => token.Term).Distinct(StringComparer.Ordinal).ToArray();
        int count = Math.Min(grams.Length, MaxGrams);
        if (count < 2)
        {
            return null;
        }

        var query = new BooleanQuery(disableCoord: true)
        {
            MinimumNumberShouldMatch = Math.Max(2, (3 * count + 4) / 5)
        };
        for (int i = 0; i < count; i++)
        {
            int index = i * (grams.Length - 1) / (count - 1);
            query.Add(new TermQuery(new Term(SearchFields.Ngram, grams[index])), Occur.SHOULD);
        }

        return query;
    }
}
