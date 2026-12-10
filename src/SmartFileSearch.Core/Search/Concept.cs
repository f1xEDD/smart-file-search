using System.Collections.Immutable;

namespace SmartFileSearch.Core.Search;

/// <summary>A meaningful unit of the query.</summary>
/// <param name="Original">The original concept text.</param>
/// <param name="Kind">The syntactic kind of the concept.</param>
/// <param name="IsNegated">Whether the concept is marked by natural negation in the query.</param>
/// <param name="Expansions">The ordered forms available for matching.</param>
public sealed record Concept(
    string Original,
    ConceptKind Kind,
    bool IsNegated,
    ImmutableArray<QueryExpansion> Expansions)
{
    /// <summary>The forms available for matching.</summary>
    public ImmutableArray<QueryExpansion> Expansions
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Expansions.IsDefault ? [] : Expansions;
}
