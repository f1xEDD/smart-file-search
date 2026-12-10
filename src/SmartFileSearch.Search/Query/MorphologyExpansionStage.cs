using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Search.Analysis;

namespace SmartFileSearch.Search.Query;

internal sealed class MorphologyExpansionStage : QueryExpansionStage
{
    private readonly SearchOptions _options;

    internal MorphologyExpansionStage(SearchOptions options)
    {
        _options = options;
        RunsInExactMode = true;
        IncludesExclusions = true;
    }

    public override int Order => 1;

    protected override IEnumerable<QueryExpansion> GetExpansions(
        ExpansionContext context, Concept concept, CancellationToken cancellationToken)
    {
        if (concept.Kind == ConceptKind.Identifier ||
            (concept.Kind == ConceptKind.Phrase && context.Mode == SearchMode.Exact))
        {
            return [];
        }

        var stems = TextAnalyzer.Analyze(concept.Original, SearchFields.Stem);
        var lemmas = TextAnalyzer.Analyze(concept.Original, SearchFields.Lemma);
        if (stems.Count == 0)
        {
            return [];
        }

        // The query builder expands positional alternatives for phrases without materializing their Cartesian product.
        IEnumerable<string> terms = stems[^1].Position > stems[0].Position
            ? [concept.Original]
            : stems.Concat(lemmas).Select(token => token.Term).Distinct(StringComparer.Ordinal);
        return terms.Select(term => new QueryExpansion(term, MatchKind.Morphological, _options.MorphologicalWeight));
    }
}
