namespace SmartFileSearch.Core.Thesaurus;

/// <summary>Provides loaded dictionaries to the search pipeline.</summary>
public interface IThesaurusProvider
{
    /// <summary>Returns the loaded dictionary layers, diagnostics, and resolved negation markers.</summary>
    Task<ThesaurusSnapshot> GetSnapshotAsync(CancellationToken cancellationToken);
}
