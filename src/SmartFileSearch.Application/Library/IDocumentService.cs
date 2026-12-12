using System.Collections.Immutable;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Core.Documents;

using Progress = SmartFileSearch.Application.Indexing.IndexingProgress;

namespace SmartFileSearch.Application.Library;

public interface IDocumentService
{
    Task<ImmutableArray<DocumentRecord>> ListAsync(CancellationToken cancellationToken);

    Task<DocumentRecord?> GetAsync(Guid documentId, CancellationToken cancellationToken);

    Task DeleteAsync(Guid documentId, CancellationToken cancellationToken);

    Task<IndexingOutcome> OpenOrIndexAsync(string path, IndexingRequest request, IProgress<Progress>? progress,
        CancellationToken cancellationToken);
}

internal sealed class DocumentService(IDocumentLibrary library, IIndexingService indexing) : IDocumentService
{
    public Task<ImmutableArray<DocumentRecord>> ListAsync(CancellationToken cancellationToken) =>
        Task.Run(() => library.ListAsync(cancellationToken), cancellationToken);

    public Task<DocumentRecord?> GetAsync(Guid documentId, CancellationToken cancellationToken) =>
        Task.Run(() => library.GetAsync(documentId, cancellationToken), cancellationToken);

    public Task DeleteAsync(Guid documentId, CancellationToken cancellationToken) =>
        Task.Run(() => library.DeleteAsync(documentId, cancellationToken), cancellationToken);

    public Task<IndexingOutcome> OpenOrIndexAsync(string path, IndexingRequest request, IProgress<Progress>? progress,
        CancellationToken cancellationToken) =>
        indexing.IndexAsync(path, request, progress, cancellationToken);
}
