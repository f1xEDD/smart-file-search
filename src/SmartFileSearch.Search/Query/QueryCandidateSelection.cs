using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;

namespace SmartFileSearch.Search.Query;

/// <summary>The expanded query, weighted candidates and normalized negation markers consumed by ranking.</summary>
public sealed record QueryCandidateSelection(ParsedQuery Query, IndexCandidates Candidates, NegationMarkers NegationMarkers)
{
    internal double? CoverageWeightTotal { get; init; }
}
