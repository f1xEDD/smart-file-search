namespace SmartFileSearch.Core.Documents;

/// <summary>Reports completed work within an indexing stage.</summary>
/// <param name="Stage">The stage reporting progress.</param>
/// <param name="ProcessedUnits">The cumulative number of processed units within this stage.</param>
/// <param name="TotalUnits">The total number of units, if available.</param>
/// <param name="Message">An optional display message.</param>
/// <remarks>
/// Hashing counts bytes. Extracting counts pages for PDF and bytes for other formats.
/// Fragmenting counts blocks. Indexing counts fragments. Committing has no units
/// and reports zero processed units with no total.
/// </remarks>
public sealed record IndexingProgress(
    IndexingStage Stage,
    long ProcessedUnits,
    long? TotalUnits,
    string? Message = null);
