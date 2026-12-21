using System.Collections.Immutable;

namespace SmartFileSearch.Core.Search;

/// <summary>The results and diagnostics from one search.</summary>
/// <param name="Results">The results in ranking order.</param>
/// <param name="NoRelevantResults">Whether all candidates failed the relevance threshold.</param>
/// <param name="Diagnostics">The timing measurements for this search.</param>
/// <param name="Notices">Localizable notices to surface to the caller.</param>
public sealed record SearchResponse(
    ImmutableArray<SearchResult> Results,
    bool NoRelevantResults,
    SearchDiagnostics Diagnostics,
    ImmutableArray<QueryNotice> Notices = default)
{
    // Retain the exact expanded forms for document preview, outside the serialized search contract.
    internal ParsedQuery? PreviewQuery { get; init; }

    /// <summary>The results in ranking order.</summary>
    public ImmutableArray<SearchResult> Results
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Results.IsDefault ? [] : Results;

    /// <summary>Notices raised during the search, in reporting order.</summary>
    public ImmutableArray<QueryNotice> Notices
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Notices.IsDefault ? [] : Notices;
}
