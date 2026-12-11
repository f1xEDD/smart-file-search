using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Thesaurus;

namespace SmartFileSearch.Search.Query;

internal sealed class ThesaurusExpansionStage : QueryExpansionStage
{
    public override int Order => 3;

    protected override IEnumerable<QueryExpansion> GetExpansions(
        ExpansionContext context, Concept concept, CancellationToken cancellationToken)
    {
        var index = ThesaurusIndex.ForSnapshot(context.Thesaurus, cancellationToken);
        // Lookup matches the original spelling and its lemma alternatives at each position.
        foreach (var expansion in Lookup(concept.Original, 1))
        {
            yield return expansion;
        }

        // Only corrections selected by the typo stage seed another lookup. Its outputs are never looked up again.
        foreach (var correction in concept.Expansions)
        {
            if (correction.Kind == MatchKind.Typo)
            {
                foreach (var expansion in Lookup(correction.Term, correction.Weight))
                {
                    yield return expansion;
                }
            }
        }

        IEnumerable<QueryExpansion> Lookup(string term, double weight)
        {
            foreach (var relation in index.Lookup(term))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var kind = relation.Type switch
                {
                    ThesaurusRelationType.Synonym => MatchKind.Synonym,
                    ThesaurusRelationType.Abbreviation => MatchKind.Abbreviation,
                    ThesaurusRelationType.Translation => MatchKind.Translation,
                    ThesaurusRelationType.Related => MatchKind.Related,
                    _ => throw new ArgumentOutOfRangeException(nameof(concept), relation.Type, "Unknown relation type.")
                };
                yield return new QueryExpansion(relation.TargetTerm, kind, weight * relation.Weight, relation.Source.Name);
            }
        }
    }
}
