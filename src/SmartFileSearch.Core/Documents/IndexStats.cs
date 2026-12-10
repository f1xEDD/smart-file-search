namespace SmartFileSearch.Core.Documents;

/// <summary>Summarizes a completed index build.</summary>
/// <param name="FragmentCount">The number of indexed fragments.</param>
/// <param name="IndexedTextBytes">The total UTF-8 byte count of fragment text, including overlap.</param>
/// <param name="IndexSizeBytes">The size of the stored index in bytes.</param>
/// <param name="BuildDuration">Elapsed index build time.</param>
/// <param name="ExtractedTextChars">The canonical extracted text length in UTF-16 units, excluding fragment overlap.</param>
public sealed record IndexStats(
    int FragmentCount,
    long IndexedTextBytes,
    long IndexSizeBytes,
    TimeSpan BuildDuration,
    long ExtractedTextChars);
