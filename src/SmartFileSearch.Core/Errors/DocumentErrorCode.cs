namespace SmartFileSearch.Core.Errors;

/// <summary>Classifies document and index failures with a user-facing recovery path.</summary>
public enum DocumentErrorCode
{
    /// <summary>The source format is unsupported.</summary>
    UnsupportedFormat,

    /// <summary>The source could not be read as a valid document.</summary>
    CorruptedDocument,

    /// <summary>The source is encrypted or requires a password.</summary>
    PasswordProtected,

    /// <summary>The PDF has no usable text layer.</summary>
    NoTextLayer,

    /// <summary>The document contains no extractable text.</summary>
    EmptyDocument,

    /// <summary>The source changed during index construction.</summary>
    FileChangedDuringIndexing,

    /// <summary>Another writer holds the index lock.</summary>
    IndexLocked,

    /// <summary>The existing index could not be read.</summary>
    CorruptedIndex,

    /// <summary>There is insufficient storage for index construction.</summary>
    InsufficientDiskSpace,

    /// <summary>The source file is missing, locked, or unreadable.</summary>
    SourceUnavailable,

    /// <summary>The index could not be written or published in local storage.</summary>
    IndexStorageFailed,
}
