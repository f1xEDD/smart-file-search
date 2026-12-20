namespace SmartFileSearch.Core.Documents;

/// <summary>Detects the source format for the library. Implemented in DocumentProcessing.</summary>
public interface IDocumentFormatDetector
{
    /// <summary>Returns the confirmed format based on the given path and file header, or null if unsupported.</summary>
    /// <remarks>Confirms ZIP-based candidates by inspecting the container when necessary.</remarks>
    DocumentFormat? Detect(string path, ReadOnlySpan<byte> header);

    internal DocumentFormat? Detect(string path, string localPath, ReadOnlySpan<byte> header) => Detect(localPath, header);
}
