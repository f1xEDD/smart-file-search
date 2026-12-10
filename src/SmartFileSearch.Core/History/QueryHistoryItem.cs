using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Core.History;

/// <summary>Stores a previously submitted search.</summary>
/// <param name="Query">The submitted query text.</param>
/// <param name="Mode">The mode used for the search.</param>
/// <param name="DocumentId">The associated document, if available.</param>
/// <param name="TimestampUtc">The time the query was submitted, in UTC.</param>
public sealed record QueryHistoryItem(
    string Query,
    SearchMode Mode,
    Guid? DocumentId,
    DateTimeOffset TimestampUtc);
