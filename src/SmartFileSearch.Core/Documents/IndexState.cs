namespace SmartFileSearch.Core.Documents;

/// <summary>Describes the lifecycle of a document index.</summary>
public enum IndexState
{
    /// <summary>No index has been built.</summary>
    None,

    /// <summary>Index construction is in progress.</summary>
    Building,

    /// <summary>The index is current and available.</summary>
    Ready,

    /// <summary>Index construction failed or was interrupted.</summary>
    Failed,

    /// <summary>Index construction was cancelled.</summary>
    Cancelled,

    /// <summary>The index needs to be rebuilt.</summary>
    Stale
}
