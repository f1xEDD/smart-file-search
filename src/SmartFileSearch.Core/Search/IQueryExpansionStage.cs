namespace SmartFileSearch.Core.Search;

/// <summary>Adds one class of matching forms to a parsed query.</summary>
/// <remarks>
/// Stages only append expansions. After the last stage the pipeline sorts expansions by
/// descending weight, then <see cref="MatchKind"/>, then term in ordinal order, and applies
/// <c>MaxExpansionsPerConcept</c> and <c>MaxExpansionsPerQuery</c>.
/// The thesaurus stage uses only the normalized original concept and its morphological
/// expansions as seeds. Typo and thesaurus expansions cannot seed further relations.
/// A thesaurus expansion uses the relation weight, which defaults to the match-kind weight
/// for that relation type. Search owns the stages and accesses term statistics through
/// its internal per-document Lucene accessor.
/// </remarks>
public interface IQueryExpansionStage
{
    /// <summary>Gets the order in which to run this stage, with smaller values running first.</summary>
    int Order { get; }

    /// <summary>Returns the query with the new expansions appended to the existing forms.</summary>
    Task<ParsedQuery> ExpandAsync(
        ExpansionContext context, ParsedQuery query, CancellationToken cancellationToken);
}
