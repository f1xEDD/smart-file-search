using SmartFileSearch.Core.Documents;

namespace SmartFileSearch.Core.Extraction;

/// <summary>Detects and streams text from one source format.</summary>
public interface IDocumentExtractor
{
    /// <summary>The format handled by this extractor.</summary>
    DocumentFormat Format { get; }

    /// <summary>Checks whether this extractor recognizes the path and available file header.</summary>
    /// <remarks>
    /// Signature checks expect a header of at least eight bytes.
    /// This method uses only the path and header. A positive result for a ZIP-based format
    /// identifies a candidate, which <see cref="IDocumentFormatDetector"/> confirms.
    /// </remarks>
    bool CanHandle(string path, ReadOnlySpan<byte> header);

    /// <summary>Opens the document and provides its metadata and stream of extracted blocks.</summary>
    /// <remarks>The caller must dispose the returned document even if it never reads any blocks.</remarks>
    Task<ExtractedDocument> ExtractAsync(
        string path, IProgress<IndexingProgress>? progress, CancellationToken cancellationToken);
}
