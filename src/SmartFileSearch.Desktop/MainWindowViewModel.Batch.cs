using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;

namespace SmartFileSearch.Desktop;

public sealed record BatchNotice(string Title, string? Limit, string? Details);

public sealed partial class MainWindowViewModel
{
    private const int BatchLimit = 100;
    private bool _shuttingDown;
    private bool _batchActive;
    private int _batchExcess;
    public string? BatchLimitMessage => _batchExcess > 0 ? Text.Format("BatchLimit", BatchLimit, _batchExcess) : null;
    public bool ShowBatchCancel => _batchActive && _indexingRow is not null && !ShowProgress;
    public string CancelIndexingNote => Text[_batchActive ? "BatchCancelNote" : "CancelIndexingNote"];

    [RelayCommand]
    private void DismissBatchSummary()
    {
        _batchResult = null;
        RefreshBatchSummary();
        NotifyPageChanged();
    }

    private int _batchPosition;
    private int _batchCount;
    private IReadOnlyList<Guid>? _pendingCpu;
    private BatchResult? _batchResult;

    [ObservableProperty]
    public partial BatchNotice? BatchSummary { get; private set; }

    public string? IndexingHeading => _batchActive
        ? Text.Format("BatchProgress", _batchPosition, _batchCount, _indexingRow?.Name ?? "")
        : _indexingRow?.Name;

    public string CpuPromptText => _pendingCpu is { Count: > 1 } pending
        ? Text.Format("BatchCpu", pending.Count) : Text["CpuPrompt"];

    private sealed record BatchEntry(string Path, DocumentListItem? Previous)
    {
        public long? LargeEstimate { get; set; }
        public string? Reason { get; set; }
    }

    private sealed record BatchSkip(string Name, string Reason);
    private sealed record BatchResult(int Added, int Excess, IReadOnlyList<BatchSkip> Skips);

    private async Task OpenBatchAsync(IReadOnlyList<string?> paths, CancellationToken cancellationToken)
    {
        _batchActive = true;
        NotifyDocumentCommands();
        var added = new List<Guid>();
        try
        {
            var entries = new List<BatchEntry>();
            int excess = 0;
            foreach (var path in paths)
            {
                if (entries.Count == BatchLimit)
                {
                    excess++;
                    continue;
                }

                var previous = _documents.FirstOrDefault(item => item.Document.FilePath.Equals(path, PathComparison));
                entries.Add(new(path ?? "", previous));
            }

            _batchExcess = excess;
            OnPropertyChanged(nameof(BatchLimitMessage));
            await Task.Run(() => InspectBatchAsync(entries, cancellationToken), cancellationToken);
            var large = entries.Where(entry => entry.LargeEstimate.HasValue).ToArray();
            if (large.Length > 0 && !await ConfirmAsync(new("BatchLargeTitle", "BatchLargeText", "BatchYes",
                [large.Length, (long)Math.Min(long.MaxValue, large.Sum(entry => (decimal)entry.LargeEstimate!.Value))]), cancellationToken))
            {
                foreach (var entry in large) entry.Reason = "BatchDeclined";
            }

            cancellationToken.ThrowIfCancellationRequested();
            CancelSemanticIndexing();
            _semanticDocument = null;
            await _semanticWork;
            _batchPosition = 0;
            _batchCount = entries.Count(entry => entry.Reason is null);
            foreach (var entry in entries)
            {
                if (entry.Reason is not null) continue;
                if (cancellationToken.IsCancellationRequested)
                {
                    entry.Reason = "OpenCancelled";
                    continue;
                }

                _batchPosition++;
                var outcome = await IndexPathAsync(entry.Path, entry.Previous, false, cancellationToken);
                if (outcome is { Status: IndexingStatus.Indexed, Document: { } document })
                {
                    added.Add(document.DocumentId);
                    // The next row refresh should include completed documents without reloading the library per file.
                    _documents = _documents.RemoveAll(item => item.Document.DocumentId == document.DocumentId)
                        .Add(new(document, true));
                }
                else
                    entry.Reason = outcome.Status switch
                    {
                        IndexingStatus.Reused => "BatchReady",
                        IndexingStatus.Cancelled => "OpenCancelled",
                        _ => (outcome.ErrorCode ?? DocumentErrorCode.IndexStorageFailed).ToString()
                    };
            }

            await TryRefreshDocumentListAsync();
            _indexingRow = null;
            ProgressDisplay = null;
            _settingsOpen = false;
            _openDocumentId = added.Count > 0 ? added[0] : null;
            ClearDocumentNotice();
            if (added.Count > 0) Filter = string.Empty;
            var skips = entries.Where(entry => entry.Reason is not null)
                .Select(entry => new BatchSkip(Path.GetFileName(Path.TrimEndingDirectorySeparator(entry.Path)), entry.Reason!))
                .ToArray();
            _batchResult = new(added.Count, excess, skips);
            RefreshBatchSummary();
            Trace.TraceInformation("Batch added={0} skipped={1} excess={2}", added.Count, skips.Length, excess);
            foreach (var group in skips.GroupBy(entry => entry.Reason))
                Trace.TraceInformation("Batch reason={0} count={1}", group.Key, group.Count());
            RefreshDocuments();
            OnPageNavigated();
        }
        finally
        {
            _batchActive = false;
            _batchExcess = 0;
            OnPropertyChanged(nameof(BatchLimitMessage));
            NotifyDocumentCommands();
        }

        if (added.Count > 0 && !_shuttingDown)
            UpdateSemanticDocument(ids: added);
    }

    private async Task InspectBatchAsync(List<BatchEntry> entries, CancellationToken cancellationToken)
    {
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (entry.Path.Length == 0)
                {
                    entry.Reason = nameof(DocumentErrorCode.SourceUnavailable);
                    continue;
                }

                var inspection = await Documents.InspectAsync(entry.Path, cancellationToken).ConfigureAwait(false);
                if (inspection.IsDirectory)
                    entry.Reason = "BatchFolder";
                else if (!DocumentInspection.CanInspectFormat(entry.Path))
                    entry.Reason = nameof(DocumentErrorCode.UnsupportedFormat);
                else if (inspection.ErrorCode is { } error)
                    entry.Reason = error.ToString();
                else if (entry.Previous is { SourceExists: true, Document.IndexState: IndexState.Ready } previous &&
                    previous.Document.SizeBytes == inspection.SizeBytes && previous.Document.LastWriteUtc == inspection.LastWriteUtc)
                    entry.Reason = "BatchReady";
                else if (inspection.IsLarge)
                    entry.LargeEstimate = inspection.EstimatedIndexBytes;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                entry.Reason = nameof(DocumentErrorCode.SourceUnavailable);
            }
        }
    }

    private void RefreshBatchSummary()
    {
        BatchSummary = _batchResult is { } result
            ? new(Text.Format("BatchSummary", result.Added, result.Skips.Count + result.Excess),
                result.Excess > 0 ? Text.Format("BatchLimit", BatchLimit, result.Excess) : null,
                result.Skips.Count == 0 ? null : string.Join(Environment.NewLine, result.Skips.Select(entry =>
                    $"{(entry.Name.Length == 0 ? Text["BatchUnknown"] : entry.Name)} — {Text[entry.Reason + "Title"]}")))
            : null;
    }
}
