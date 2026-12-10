using System.Collections.Immutable;

namespace SmartFileSearch.Core.Search;

/// <summary>Holds the ordered elements produced by query parsing.</summary>
/// <param name="Concepts">The concepts in query order.</param>
/// <param name="Exclusions">Explicitly excluded concepts, in query order.</param>
/// <param name="Notices">Localizable parser notices, such as truncation.</param>
public sealed record ParsedQuery(
    ImmutableArray<Concept> Concepts,
    ImmutableArray<Concept> Exclusions,
    ImmutableArray<QueryNotice> Notices = default)
{
    /// <summary>The search concepts in query order.</summary>
    public ImmutableArray<Concept> Concepts
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Concepts.IsDefault ? [] : Concepts;

    /// <summary>Explicitly excluded concepts, in query order.</summary>
    public ImmutableArray<Concept> Exclusions
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Exclusions.IsDefault ? [] : Exclusions;

    /// <summary>Notices raised while parsing, in reporting order.</summary>
    public ImmutableArray<QueryNotice> Notices
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Notices.IsDefault ? [] : Notices;
}
