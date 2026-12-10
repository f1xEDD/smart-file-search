using System.Collections.Immutable;
using SmartFileSearch.Core.Thesaurus;

namespace SmartFileSearch.Core.Search;

/// <summary>Provides the inputs shared by ranking features.</summary>
/// <param name="Query">The parsed and expanded query.</param>
/// <param name="Candidate">The candidate being evaluated.</param>
/// <param name="NormalizedBm25">The BM25 score normalized across the candidate set.</param>
/// <param name="ConceptIdfWeights">Inverse document frequency weights in parsed query concept order.</param>
/// <param name="Matches">The occurrences produced once for this candidate by the Search matcher.</param>
/// <param name="NegationMarkers">The resolved markers from the thesaurus snapshot used for parsing.</param>
/// <remarks>
/// A single matcher in Search re-analyzes each stored fragment with the same analyzer used
/// for indexing and uses no term vectors. Ranking features, explanations, and highlights
/// all consume the same matches. The matcher uses the per-document index accessor internal to Search.
/// </remarks>
public sealed record RankingContext(
    ParsedQuery Query,
    IndexCandidate Candidate,
    double NormalizedBm25,
    ImmutableArray<double> ConceptIdfWeights,
    ImmutableArray<TermMatch> Matches,
    NegationMarkers NegationMarkers)
{
    /// <summary>Inverse document frequency weights in parsed query concept order.</summary>
    public ImmutableArray<double> ConceptIdfWeights
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = ConceptIdfWeights.IsDefault ? [] : ConceptIdfWeights;

    /// <summary>The fragment occurrences shared by features, explanations, and highlights.</summary>
    public ImmutableArray<TermMatch> Matches
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Matches.IsDefault ? [] : Matches;
}
