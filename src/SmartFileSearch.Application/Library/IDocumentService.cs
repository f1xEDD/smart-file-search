using System.Collections.Immutable;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Core.Documents;

using Progress = SmartFileSearch.Application.Indexing.IndexingProgress;

namespace SmartFileSearch.Application.Library;

public sealed record DocumentListItem(DocumentRecord Document, bool SourceExists);

public interface IDocumentService
{
    Task<ImmutableArray<DocumentListItem>> ListAsync(CancellationToken cancellationToken);

    Task<DocumentRecord?> GetAsync(Guid documentId, CancellationToken cancellationToken);

    Task DeleteAsync(Guid documentId, CancellationToken cancellationToken);

    Task<IndexingOutcome> OpenOrIndexAsync(string path, IndexingRequest request, IProgress<Progress>? progress,
        CancellationToken cancellationToken);
}

internal sealed class DocumentService(IDocumentLibrary library, IIndexingService indexing) : IDocumentService
{
    public Task<ImmutableArray<DocumentListItem>> ListAsync(CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            var records = await library.ListAsync(cancellationToken).ConfigureAwait(false);
            var items = ImmutableArray.CreateBuilder<DocumentListItem>(records.Length);
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                items.Add(new DocumentListItem(record, File.Exists(record.FilePath)));
            }
            return items.MoveToImmutable();
        }, cancellationToken);

    public Task<DocumentRecord?> GetAsync(Guid documentId, CancellationToken cancellationToken) =>
        Task.Run(() => library.GetAsync(documentId, cancellationToken), cancellationToken);

    public Task DeleteAsync(Guid documentId, CancellationToken cancellationToken) =>
        Task.Run(() => library.DeleteAsync(documentId, cancellationToken), cancellationToken);

    public Task<IndexingOutcome> OpenOrIndexAsync(string path, IndexingRequest request, IProgress<Progress>? progress,
        CancellationToken cancellationToken) =>
        indexing.IndexAsync(path, request, progress, cancellationToken);
}
