using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Search.Analysis;

namespace SmartFileSearch.Search.Query;

internal sealed class PartialExpansionStage(SearchOptions options) : QueryExpansionStage
{
    public override int Order => 4;

    protected override IEnumerable<QueryExpansion> GetExpansions(
        ExpansionContext context, Concept concept, CancellationToken cancellationToken) =>
        concept.Kind == ConceptKind.Term
            ? TextAnalyzer.Analyze(concept.Original, SearchFields.Ngram)
                .Select(token => token.Term).Distinct(StringComparer.Ordinal)
                .Select(term => new QueryExpansion(term, MatchKind.Partial, options.PartialWeight))
            : [];
}
