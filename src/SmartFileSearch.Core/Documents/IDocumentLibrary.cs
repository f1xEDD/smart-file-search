using System.Collections.Immutable;

namespace SmartFileSearch.Core.Documents;

/// <summary>Maintains the local registry and lifecycle of document indexes.</summary>
public interface IDocumentLibrary
{
    /// <summary>Opens or registers a source file and resolves the current state of its index.</summary>
    /// <remarks>
    /// Delegates format detection to the injected <see cref="IDocumentFormatDetector"/>.
    /// An existing index with a schema or analyzer version that differs from
    /// <see cref="IIndexVersionProvider"/> is marked <see cref="IndexState.Stale"/>.
    /// </remarks>
    Task<DocumentRecord> OpenAsync(
        string path, IProgress<IndexingProgress>? progress, CancellationToken cancellationToken);

    /// <summary>Finds a registered document by identifier.</summary>
    Task<DocumentRecord?> GetAsync(Guid documentId, CancellationToken cancellationToken);

    /// <summary>Lists registered documents.</summary>
    Task<ImmutableArray<DocumentRecord>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Persists the document metadata and index lifecycle changes.</summary>
    Task UpdateAsync(DocumentRecord document, CancellationToken cancellationToken);

    /// <summary>Removes a document record and its stored index.</summary>
    Task DeleteAsync(Guid documentId, CancellationToken cancellationToken);

    /// <summary>Recovers interrupted builds and cleans up their temporary indexes.</summary>
    Task RecoverInterruptedBuildsAsync(CancellationToken cancellationToken);
}
