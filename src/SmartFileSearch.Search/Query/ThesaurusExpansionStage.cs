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
        foreach (var relation in index.Lookup(concept.Original))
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
            yield return new QueryExpansion(relation.TargetTerm, kind, relation.Weight, relation.Source.Name);
        }
    }
}
