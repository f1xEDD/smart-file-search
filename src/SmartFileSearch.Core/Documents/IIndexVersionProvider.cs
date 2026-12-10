namespace SmartFileSearch.Core.Documents;

/// <summary>Provides the current versions used by the library to detect stale indexes.</summary>
public interface IIndexVersionProvider
{
    /// <summary>The current persistent index schema version.</summary>
    int IndexSchemaVersion { get; }

    /// <summary>The current text analyzer version.</summary>
    int AnalyzerVersion { get; }
}
