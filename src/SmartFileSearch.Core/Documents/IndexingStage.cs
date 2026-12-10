namespace SmartFileSearch.Core.Documents;

/// <summary>Identifies a stage of document indexing.</summary>
public enum IndexingStage
{
    /// <summary>Calculating the source file digest.</summary>
    Hashing,

    /// <summary>Reading structural blocks.</summary>
    Extracting,

    /// <summary>Grouping blocks into fragments.</summary>
    Fragmenting,

    /// <summary>Writing fragments to the index.</summary>
    Indexing,

    /// <summary>Publishing the completed index.</summary>
    Committing
}
