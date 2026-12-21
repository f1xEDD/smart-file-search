namespace SmartFileSearch.Core.Search;

/// <summary>Explains the contribution from a matching query concept.</summary>
/// <param name="ConceptIndex">The zero-based index of the concept in the parsed query.</param>
/// <param name="Original">The original query concept.</param>
/// <param name="MatchedForm">The term or phrase matched in the result.</param>
/// <param name="Kind">The kind of match.</param>
/// <param name="Contribution">The contribution from this match.</param>
public sealed record ConceptMatch(
    int ConceptIndex,
    string Original,
    string MatchedForm,
    MatchKind Kind,
    double Contribution)
{
    /// <summary>Whether the explained match comes from the heading rather than the fragment body.</summary>
    public bool InHeading { get; init; }

    /// <summary>Whether the index-derived smart IDF was at the floor for this concept.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AtIdfFloor { get; init; }
}
