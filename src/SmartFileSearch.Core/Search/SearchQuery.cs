namespace SmartFileSearch.Core.Search;

/// <summary>Specifies the user input and search controls.</summary>
/// <param name="Text">The original query text.</param>
/// <param name="Mode">The search mode.</param>
/// <param name="Sensitivity">The coverage sensitivity.</param>
/// <param name="MaxResults">The maximum number of results to return.</param>
public sealed record SearchQuery(
    string Text,
    SearchMode Mode = SearchMode.Smart,
    SearchSensitivity Sensitivity = SearchSensitivity.Medium,
    int MaxResults = 20)
{
    internal int ReservedSemanticResults { get; init; }

    /// <summary>The positive maximum number of results to return.</summary>
    public int MaxResults
    {
        get;
        init => field = ValidateMaxResults(value);
    } = ValidateMaxResults(MaxResults);

    private static int ValidateMaxResults(int maxResults)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResults, nameof(MaxResults));
        return maxResults;
    }
}
