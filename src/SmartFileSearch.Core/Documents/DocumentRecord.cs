namespace SmartFileSearch.Core.Documents;

/// <summary>Represents a document and its index in the local library.</summary>
/// <param name="DocumentId">The stable identifier of the document.</param>
/// <param name="FilePath">The path to the original file.</param>
/// <param name="FileName">The name of the original file.</param>
/// <param name="SizeBytes">The last recorded source file size.</param>
/// <param name="LastWriteUtc">The last recorded source modification time in UTC.</param>
/// <param name="ContentSha256">The SHA-256 digest of the recorded file content.</param>
/// <param name="Format">The detected source format.</param>
/// <param name="Metadata">The extracted file metadata.</param>
/// <param name="IndexState">The current index lifecycle state.</param>
/// <param name="IndexSchemaVersion">The schema version of the index.</param>
/// <param name="AnalyzerVersion">The version of the analysis pipeline used to build the index.</param>
/// <param name="IndexedAtUtc">The UTC timestamp of the last successful build.</param>
/// <param name="Stats">Statistics from the last successful build, when available.</param>
public sealed record DocumentRecord(
    Guid DocumentId,
    string FilePath,
    string FileName,
    long SizeBytes,
    DateTimeOffset LastWriteUtc,
    string ContentSha256,
    DocumentFormat Format,
    DocumentMetadata Metadata,
    IndexState IndexState,
    int IndexSchemaVersion,
    int AnalyzerVersion,
    DateTimeOffset? IndexedAtUtc,
    IndexStats? Stats);
