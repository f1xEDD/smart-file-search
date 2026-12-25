using System.Collections.Immutable;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.DocumentProcessing.FormatDetection;

using Progress = SmartFileSearch.Application.Indexing.IndexingProgress;

namespace SmartFileSearch.Application.Library;

public sealed record DocumentListItem(DocumentRecord Document, bool SourceExists);

public sealed record DocumentInspection(long SizeBytes, bool IsLarge, long EstimatedIndexBytes,
    DocumentErrorCode? ErrorCode = null)
{
    public DateTimeOffset? LastWriteUtc { get; init; }
    public bool IsDirectory { get; init; }

    public static bool CanInspectFormat(string path) =>
        !Path.HasExtension(path) || DocumentFormatDetector.SupportsExtension(Path.GetExtension(path));
}

public interface IDocumentService
{
    Task<ImmutableArray<DocumentListItem>> ListAsync(CancellationToken cancellationToken);

    Task<DocumentRecord?> GetAsync(Guid documentId, CancellationToken cancellationToken);

    Task DeleteAsync(Guid documentId, CancellationToken cancellationToken);

    Task<DocumentInspection> InspectAsync(string path, CancellationToken cancellationToken);

    Task<IndexingOutcome> OpenOrIndexAsync(string path, IndexingRequest request, IProgress<Progress>? progress,
        CancellationToken cancellationToken);

    Task<SemanticIndexOutcome?> BuildSemanticIndexAsync(Guid documentId, IProgress<Progress>? progress,
        bool allowCpu, CancellationToken cancellationToken) => BuildSemanticIndexAsync(documentId, progress, cancellationToken);

    Task<SemanticIndexOutcome?> BuildSemanticIndexAsync(Guid documentId, IProgress<Progress>? progress,
        CancellationToken cancellationToken) => Task.FromResult<SemanticIndexOutcome?>(null);
}

internal sealed class DocumentService(IDocumentLibrary library, IIndexingService indexing, DocumentIndexingService inspector,
    SemanticIndex semanticIndex)
    : IDocumentService
{
    public Task<DocumentInspection> InspectAsync(string path, CancellationToken cancellationToken) =>
        Task.Run(() => inspector.Inspect(path), cancellationToken);

    public Task<ImmutableArray<DocumentListItem>> ListAsync(CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            var records = await library.ListAsync(cancellationToken).ConfigureAwait(false);
            var items = ImmutableArray.CreateBuilder<DocumentListItem>(records.Length);
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                items.Add(new DocumentListItem(record, DocumentLibrary.SourceExists(record.FilePath)));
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

    public Task<SemanticIndexOutcome?> BuildSemanticIndexAsync(Guid documentId, IProgress<Progress>? progress,
        CancellationToken cancellationToken) => BuildSemanticIndexAsync(documentId, progress, true, cancellationToken);

    public async Task<SemanticIndexOutcome?> BuildSemanticIndexAsync(Guid documentId, IProgress<Progress>? progress,
        bool allowCpu, CancellationToken cancellationToken)
    {
        var document = await library.GetAsync(documentId, cancellationToken).ConfigureAwait(false);
        if (document is null || semanticIndex.Start(document, progress, allowCpu, cancellationToken) is not { } work)
        {
            return null;
        }

        return await work.ConfigureAwait(false);
    }
}
