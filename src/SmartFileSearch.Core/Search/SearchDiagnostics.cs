namespace SmartFileSearch.Core.Search;

/// <summary>Measures the elapsed times of the search pipeline.</summary>
/// <param name="Parsing">Time spent parsing the query.</param>
/// <param name="Expansion">Time spent expanding query concepts.</param>
/// <param name="CandidateSelection">Time spent reading candidates from the index.</param>
/// <param name="Ranking">Time spent ranking and assembling results.</param>
/// <param name="Total">End-to-end search time.</param>
public sealed record SearchDiagnostics(
    TimeSpan Parsing,
    TimeSpan Expansion,
    TimeSpan CandidateSelection,
    TimeSpan Ranking,
    TimeSpan Total);
