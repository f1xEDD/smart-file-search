using System.Collections.Immutable;
using Avalonia.Controls;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Desktop.Resources;
using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;
using Progress = SmartFileSearch.Application.Indexing.IndexingProgress;

namespace SmartFileSearch.Desktop.Tests;

internal sealed class TestDocumentPicker : IDocumentFilePicker
{
    public string? Path { get; set; }
    public Func<CancellationToken, Task<string?>>? Pick { get; set; }
    public int Calls { get; private set; }

    public IReadOnlyList<string?>? Paths { get; set; }

    public async Task<IReadOnlyList<string?>> PickAsync(TopLevel owner, LocalizedText text, CancellationToken cancellationToken)
    {
        Calls++;
        var path = Pick is { } pick ? await pick(cancellationToken) : Path;
        return Paths ?? (path is null ? [] : [path]);
    }
}

internal sealed class TestDocumentService : IDocumentService
{
    public ImmutableArray<DocumentListItem> Items { get; set; } = [];
    public DocumentInspection Inspection { get; set; } = new(128, false, 32L * 1024 * 1024);
    public Func<string, IndexingRequest, IProgress<Progress>?, CancellationToken, Task<IndexingOutcome>>? Build { get; set; }
    public Func<IProgress<Progress>?, CancellationToken, Task<SemanticIndexOutcome?>>? BuildSemantic { get; set; }
    public Func<CancellationToken, Task>? Delete { get; set; }
    public Exception? ListFailure { get; set; }
    public int Opens { get; private set; }
    public int Deletes { get; private set; }
    public IndexingRequest? LastRequest { get; private set; }

    public Task<ImmutableArray<DocumentListItem>> ListAsync(CancellationToken cancellationToken) =>
        ListFailure is { } failure ? Task.FromException<ImmutableArray<DocumentListItem>>(failure) : Task.FromResult(Items);
    public Task<DocumentRecord?> GetAsync(Guid documentId, CancellationToken cancellationToken) =>
        Task.FromResult(Items.FirstOrDefault(item => item.Document.DocumentId == documentId)?.Document);

    public async Task DeleteAsync(Guid documentId, CancellationToken cancellationToken)
    {
        if (Delete is { } delete)
        {
            await delete(cancellationToken);
        }

        Items = Items.RemoveAll(item => item.Document.DocumentId == documentId);
        Deletes++;
    }

    public Func<string, DocumentInspection>? Inspect { get; set; }
    public Task<DocumentInspection> InspectAsync(string path, CancellationToken cancellationToken) =>
        Task.FromResult(Inspect?.Invoke(path) ?? Inspection);

    public Guid? LastSemanticId { get; private set; }
    public bool? CpuAllowed { get; private set; }

    public Task<SemanticIndexOutcome?> BuildSemanticIndexAsync(Guid documentId, IProgress<Progress>? progress,
        bool allowCpu, CancellationToken cancellationToken)
    {
        LastSemanticId = documentId;
        CpuAllowed = allowCpu;
        return BuildSemanticIndexAsync(documentId, progress, cancellationToken);
    }

    public Task<SemanticIndexOutcome?> BuildSemanticIndexAsync(Guid documentId, IProgress<Progress>? progress,
        CancellationToken cancellationToken) => BuildSemantic?.Invoke(progress, cancellationToken) ??
        Task.FromResult<SemanticIndexOutcome?>(null);

    public async Task<IndexingOutcome> OpenOrIndexAsync(string path, IndexingRequest request, IProgress<Progress>? progress,
        CancellationToken cancellationToken)
    {
        Opens++;
        LastRequest = request;
        var outcome = Build is { } build ? await build(path, request, progress, cancellationToken) :
            new IndexingOutcome(IndexingStatus.Indexed, Item(path).Document, []);
        if (outcome is { Status: IndexingStatus.Indexed or IndexingStatus.Reused, Document: { } document })
        {
            Items = Items.RemoveAll(item => item.Document.DocumentId == document.DocumentId).Add(new(document, true));
        }

        return outcome;
    }

    public static DocumentListItem Item(string path, IndexState state = IndexState.Ready, bool sourceExists = true,
        DateTimeOffset? indexed = null, DateTimeOffset? written = null)
    {
        bool pdf = System.IO.Path.GetExtension(path) == ".pdf";
        return new(new DocumentRecord(Guid.NewGuid(), path, System.IO.Path.GetFileName(path), 1_234_567,
            written ?? DateTimeOffset.UnixEpoch, "synthetic-hash", pdf ? FileFormat.Pdf : FileFormat.Txt,
            pdf ? new("Calibration handbook", "Quality team", PageCount: 1540) : new(), state, 1, 1, indexed, null),
            sourceExists);
    }
}
