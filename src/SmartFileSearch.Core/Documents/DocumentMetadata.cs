namespace SmartFileSearch.Core.Documents;

/// <summary>Metadata reported by a document extractor.</summary>
/// <param name="Title">The embedded title, if available.</param>
/// <param name="Author">The embedded author, if available.</param>
/// <param name="Created">The embedded creation timestamp.</param>
/// <param name="Modified">The embedded modification timestamp.</param>
/// <param name="PageCount">The page count when available.</param>
public sealed record DocumentMetadata(
    string? Title = null,
    string? Author = null,
    DateTimeOffset? Created = null,
    DateTimeOffset? Modified = null,
    int? PageCount = null);
