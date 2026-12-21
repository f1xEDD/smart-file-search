using System.Collections.Immutable;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Application.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;
using Progress = SmartFileSearch.Application.Indexing.IndexingProgress;

namespace SmartFileSearch.Desktop;

public sealed partial class MainWindowViewModel
{
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly Dictionary<Guid, (string Hash, ImmutableArray<ExtractionWarning> Warnings)> _warnings = [];
    private readonly Dictionary<Guid, NoticeState> _failedOpens = [];
    private Func<Task>? _cancelDocument;
    private CancellationToken _documentToken;
    private Task _documentWork = Task.CompletedTask;
    private Task _documentCancelTask = Task.CompletedTask;
    private (Guid Id, DateTimeOffset? IndexedAt)? _semanticDocument;
    private CancellationTokenSource? _semanticCancellation;
    private Task _semanticWork = Task.CompletedTask;
    private double? _semanticFraction;
    private TimeSpan? _remaining;
    private SemanticIndex? _semanticIndex;

    [ObservableProperty]
    public partial bool ShowCpuPrompt { get; private set; }

    public bool CpuAsk => _settings.CpuIndexing == CpuIndexing.Ask;
    public bool CpuBuild => _settings.CpuIndexing == CpuIndexing.Build;
    public bool CpuNever => _settings.CpuIndexing == CpuIndexing.Never;

    [RelayCommand]
    private void SetCpuIndexing(CpuIndexing mode)
    {
        if (mode == _settings.CpuIndexing) return;
        UpdateSettings(_settings with { CpuIndexing = mode });
        RestartSemanticIndexing();
    }

    [RelayCommand]
    private void ApproveCpu() => RestartSemanticIndexing(true);

    private void RestartSemanticIndexing(bool approved = false)
    {
        CancelSemanticIndexing();
        _semanticDocument = null;
        UpdateSemanticDocument(approved);
    }

    private void OnRepairRequested(Guid id) => Dispatcher.UIThread.Post(() =>
    {
        if (_semanticIndex is not null && _semanticDocument?.Id == id && _semanticCancellation is null)
            RestartSemanticIndexing();
    });

    private TopLevel? _windowOwner;
    private DocumentRow? _indexingRow;
    private LatestProgress? _latestProgress;
    private long _indexingStarted;
    private int? _indexingPages;
    private NoticeState? _notice;
    private string? _noticeName;
    private ConfirmationState? _confirmation;

    private IDocumentService Documents => _services.GetRequiredService<IDocumentService>();
    private bool HasDocumentPage => OpenDocument is not null || _notice is not null;
    public bool ShowProgress => ShowDocument && _indexingRow?.Id == _openDocumentId && _indexingRow is not null;
    public bool ShowCard => ShowDocument && !ShowProgress && Card is not null;
    public bool HasDocumentNotice => Notice is not null;
    public bool HasDocumentConfirmation => Confirmation is not null;
    public bool ShowSemanticIndexProgress => _semanticFraction.HasValue;
    public string? SemanticIndexProgress => _semanticFraction is double fraction
        ? Text.Format("SemanticIndexProgress", fraction) + (_remaining is { } time
            ? Text.Format("SemanticEta", Math.Max(1, Math.Ceiling(time.TotalMinutes))) : "") : null;
    public bool CanCancelIndexing => ShowProgress && !_documentToken.IsCancellationRequested && _cancelDocument is not null;
    internal IndexingStatus? LastIndexingStatus { get; private set; }

    [ObservableProperty]
    public partial IndexingDisplay? ProgressDisplay { get; private set; }

    [ObservableProperty]
    public partial DocumentCard? Card { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDocumentNotice))]
    [NotifyCanExecuteChangedFor(nameof(HandleNoticeActionCommand))]
    public partial DocumentNotice? Notice { get; private set; }

    [ObservableProperty]
    public partial DocumentConfirmation? Confirmation { get; private set; }

    [ObservableProperty]
    public partial bool IsDraggingFiles { get; internal set; }

    internal void AttachWindow(TopLevel owner)
    {
        _windowOwner = owner;
        OpenSourceCommand.NotifyCanExecuteChanged();
        CopyPreviewCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(IsReady), AllowConcurrentExecutions = true)]
    private Task ChooseFileAsync() => HasDocumentConfirmation ? Task.CompletedTask : StartDocumentWork(ChooseAndOpenAsync);

    private async Task ChooseAndOpenAsync(CancellationToken cancellationToken)
    {
        if (_windowOwner is null)
        {
            return;
        }

        var picker = _services.GetRequiredService<IDocumentFilePicker>();
        string? path = await picker.PickAsync(_windowOwner, Text, cancellationToken);
        if (path is not null)
        {
            await OpenPathAsync(path, force: false, cancellationToken);
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task OpenDroppedFilesAsync(IReadOnlyList<string?> paths)
    {
        if (!IsReady || HasDocumentConfirmation || paths.Count == 0)
        {
            return Task.CompletedTask;
        }

        return StartDocumentWork(token =>
        {
            if (paths.Count == 1 && paths[0] is { } path)
            {
                return OpenPathAsync(path, force: false, token);
            }

            ShowNotice("DropSeveral");
            return Task.CompletedTask;
        });
    }

    private bool CanReindex() => Card?.CanReindex == true && _cancelDocument is null;
    private bool CanDeleteIndex() => OpenDocument?.Item is not null && _cancelDocument is null;
    private bool CanHandleNoticeAction() => Notice?.Action is not null && _cancelDocument is null;

    [RelayCommand(CanExecute = nameof(CanReindex))]
    private Task ReindexAsync() => CanReindex() && OpenDocument?.Item is { } item
        ? StartDocumentWork(token => OpenPathAsync(item.Document.FilePath, force: true, token))
        : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanDeleteIndex))]
    private Task DeleteIndexAsync() => OpenDocument?.Item is { } item
        ? StartDocumentWork(token => DeleteIndexAsync(item.Document, token))
        : Task.CompletedTask;

    private async Task DeleteIndexAsync(DocumentRecord document, CancellationToken cancellationToken)
    {
        if (!await ConfirmAsync(new("DeleteIndexTitle", "DeleteIndexText", "DeleteIndex", [document.FileName]), cancellationToken))
        {
            return;
        }

        try
        {
            await Task.Run(() => Documents.DeleteAsync(document.DocumentId, cancellationToken), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Trace.TraceWarning("Index deletion failed: {0}", exception.GetType().Name);
            ShowNotice("DeleteIndexFailed");
            return;
        }

        _warnings.Remove(document.DocumentId);
        _failedOpens.Remove(document.DocumentId);
        _documents = _documents.RemoveAll(item => item.Document.DocumentId == document.DocumentId);
        if (_openDocumentId == document.DocumentId)
        {
            OpenStart();
        }

        await TryRefreshDocumentListAsync();
        RefreshDocuments();
        NotifyPageChanged();
    }

    [RelayCommand(CanExecute = nameof(CanHandleNoticeAction))]
    private Task HandleNoticeActionAsync() => _notice switch
    {
        { Key: nameof(DocumentErrorCode.UnsupportedFormat) or nameof(DocumentErrorCode.SourceUnavailable) } =>
            StartDocumentWork(ChooseAndOpenAsync),
        { Path: { } path } notice => StartDocumentWork(token => OpenPathAsync(path,
            notice.Force || notice.Key is nameof(DocumentErrorCode.FileChangedDuringIndexing) or nameof(DocumentErrorCode.CorruptedIndex), token)),
        _ => Task.CompletedTask
    };

    [RelayCommand(CanExecute = nameof(CanCancelIndexing))]
    private void CancelIndexing() => RequestDocumentCancellation();

    private bool CanEscape() => HasDocumentConfirmation || ShowSettings || CanCancelIndexing || GeneratingAnswer || CanClearQuery;

    [RelayCommand(CanExecute = nameof(CanEscape))]
    private void Escape()
    {
        if (HasDocumentConfirmation)
        {
            RejectDocumentConfirmation();
        }
        else if (ShowSettings)
        {
            GoBack();
        }
        else if (CanCancelIndexing)
        {
            CancelIndexing();
        }
        else if (GeneratingAnswer)
        {
            CancelAnswer();
        }
        else if (CanClearQuery)
        {
            ClearQuery();
        }
    }

    [RelayCommand]
    private void AcceptDocumentConfirmation() => _confirmation?.Answer.TrySetResult(true);

    [RelayCommand]
    private void RejectDocumentConfirmation() => _confirmation?.Answer.TrySetResult(false);

    private Task StartDocumentWork(Func<CancellationToken, Task> operation)
    {
        if (_cancelDocument is not null)
        {
            if (_latestProgress is not null)
            {
                ShowNotice("AlreadyIndexing", selectIndexing: true);
            }

            return Task.CompletedTask;
        }

        return _documentWork = RunDocumentWorkAsync(operation);
    }

    private async Task RunDocumentWorkAsync(Func<CancellationToken, Task> operation)
    {
        using var cancellation = new CancellationTokenSource();
        _cancelDocument = cancellation.CancelAsync;
        _documentToken = cancellation.Token;
        _documentCancelTask = Task.CompletedTask;
        NotifyDocumentCommands();
        try
        {
            await operation(_documentToken);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("Document operation failed: {0}", exception.GetType().Name);
            ShowNotice(nameof(DocumentErrorCode.IndexStorageFailed));
        }
        finally
        {
            try
            {
                await _documentCancelTask;
            }
            catch (Exception exception)
            {
                Trace.TraceWarning("Document cancellation failed: {0}", exception.GetType().Name);
            }

            _cancelDocument = null;
            NotifyDocumentCommands();
        }
    }

    private void RequestDocumentCancellation()
    {
        if (_cancelDocument is { } cancel && !_documentToken.IsCancellationRequested)
        {
            _documentCancelTask = cancel();
            NotifyDocumentCommands();
        }
    }

    private async Task OpenPathAsync(string path, bool force, CancellationToken cancellationToken)
    {
        LastIndexingStatus = null;
        var inspection = await Task.Run(() => Documents.InspectAsync(path, cancellationToken), cancellationToken);
        if (inspection.ErrorCode is { } error)
        {
            LastIndexingStatus = IndexingStatus.Failed;
            var unavailable = _documents.FirstOrDefault(item => item.Document.FilePath.Equals(path, PathComparison));
            if (unavailable is not null)
            {
                _documents = _documents.Replace(unavailable, unavailable with { SourceExists = false });
                RefreshDocuments();
            }

            ShowNotice(error.ToString(), path, force);
            return;
        }

        var previous = _documents.FirstOrDefault(item => item.Document.FilePath.Equals(path, PathComparison));
        bool unchanged = previous is { SourceExists: true, Document.IndexState: IndexState.Ready } &&
            previous.Document.SizeBytes == inspection.SizeBytes && previous.Document.LastWriteUtc == inspection.LastWriteUtc;
        if (inspection.IsLarge && (force || !unchanged) && !await ConfirmAsync(new("LargeDocumentTitle", "LargeDocumentText", "IndexDocument",
                [Path.GetFileName(path), inspection.SizeBytes, inspection.EstimatedIndexBytes]), cancellationToken))
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var previousId = _openDocumentId;
        var row = new DocumentRow(previous?.Document.DocumentId ?? Guid.NewGuid(), Path.GetFileName(path),
            previous?.Document.Format, DocumentRow.FormatAvatar(previous?.Document.Format, Text),
            Text.Format("IndexingSubtitle", 0), string.Empty);
        var progress = new LatestProgress();
        _latestProgress = progress;
        _indexingStarted = _clock.GetTimestamp();
        _indexingPages = previous?.Document.Metadata.PageCount;
        _indexingRow = row;
        ClearDocumentNotice();
        _openDocumentId = row.Id;
        _settingsOpen = false;
        RefreshIndexingDisplay();
        RefreshDocuments();
        OnPageNavigated();

        IndexingOutcome outcome;
        using var timer = new PeriodicTimer(ProgressInterval);
        var ticks = UpdateWhileIndexingAsync(timer);
        try
        {
            outcome = await Task.Run(() => Documents.OpenOrIndexAsync(path,
                new(force) { BuildSemanticIndex = false }, progress, cancellationToken),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = new(IndexingStatus.Cancelled, previous?.Document, []);
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("Indexing failed: {0}", exception.GetType().Name);
            outcome = new(IndexingStatus.Failed, previous?.Document, [], DocumentErrorCode.IndexStorageFailed);
        }
        finally
        {
            timer.Dispose();
            await ticks;
            _latestProgress = null;
        }

        LastIndexingStatus = outcome.Status;
        NoticeState? notice = outcome.Status switch
        {
            IndexingStatus.Cancelled => new("OpenCancelled", null, path, force),
            IndexingStatus.Failed => new(outcome.ErrorCode?.ToString() ?? nameof(DocumentErrorCode.IndexStorageFailed),
                outcome.RequiredBytes, path, force),
            _ => null
        };
        if (outcome.Document is { } document)
        {
            if (outcome.Status == IndexingStatus.Indexed)
            {
                _warnings[document.DocumentId] = (document.ContentSha256, outcome.Warnings);
            }

            if (outcome.Status == IndexingStatus.Failed && notice is not null)
            {
                _failedOpens[document.DocumentId] = notice;
            }
            else if (outcome.Status is IndexingStatus.Indexed or IndexingStatus.Reused)
            {
                _failedOpens.Remove(document.DocumentId);
            }
        }

        await RefreshAfterIndexingAsync(row, outcome, notice, previousId);
    }

    private async Task RefreshAfterIndexingAsync(DocumentRow row, IndexingOutcome outcome, NoticeState? notice, Guid? previousId)
    {
        await TryRefreshDocumentListAsync();
        if (_openDocumentId == row.Id)
        {
            _openDocumentId = outcome.Status == IndexingStatus.Cancelled ? previousId : outcome.Document?.DocumentId;
            if (notice is null && !row.Name.Contains(Filter.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                Filter = string.Empty;
            }

            _notice = notice;
            _noticeName = notice is null ? null : row.Name;
            RefreshDocumentNotice();
        }

        _indexingRow = null;
        ProgressDisplay = null;
        RefreshDocuments();
        NotifyPageChanged();
    }

    private async Task TryRefreshDocumentListAsync()
    {
        try
        {
            _documents = await Task.Run(() => Documents.ListAsync(CancellationToken.None));
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("Document list refresh failed: {0}", exception.GetType().Name);
        }
    }

    private async Task UpdateWhileIndexingAsync(PeriodicTimer timer)
    {
        long lastUpdate = Stopwatch.GetTimestamp();
        while (await timer.WaitForNextTickAsync())
        {
            long now = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(lastUpdate, now) >= ProgressInterval)
            {
                RefreshIndexingDisplay();
                lastUpdate = now;
            }
        }
    }

    private void RefreshIndexingDisplay()
    {
        if (_latestProgress is { } progress && _indexingRow is { } row)
        {
            var current = progress.Value;
            ProgressDisplay = IndexingDisplay.Create(current, progress.Pages ?? _indexingPages,
                _clock.GetElapsedTime(_indexingStarted), Text);
            row.Subtitle = Text.Format("IndexingSubtitle", ProgressDisplay.Fraction);
        }
    }

    private async Task<bool> ConfirmAsync(ConfirmationState state, CancellationToken cancellationToken)
    {
        _confirmation = state;
        RefreshConfirmation();
        try
        {
            return await state.Answer.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            _confirmation = null;
            RefreshConfirmation();
        }
    }

    private void RefreshConfirmation()
    {
        bool wasVisible = HasDocumentConfirmation;
        Confirmation = _confirmation is { } state ? new(Text[state.Title], Text.Format(state.Description,
            state.Arguments.Select(arg => arg is long bytes ? DocumentRow.FormatSize(bytes, Text) : arg).ToArray()),
            Text[state.Action]) : null;
        if (wasVisible != HasDocumentConfirmation)
        {
            OnPropertyChanged(nameof(HasDocumentConfirmation));
        }

        EscapeCommand.NotifyCanExecuteChanged();
    }

    private void ShowNotice(string key, string? path = null, bool force = false, bool selectIndexing = false)
    {
        if (selectIndexing && _indexingRow is { } row)
        {
            _openDocumentId = row.Id;
            OpenDocument = row;
        }
        else if (path is not null && OpenDocument?.Item?.Document.FilePath.Equals(path, PathComparison) != true)
        {
            _openDocumentId = null;
            OpenDocument = null;
        }

        _settingsOpen = false;
        _noticeName = path is null ? null : Path.GetFileName(path);
        _notice = new(key, null, path, force);
        RefreshDocumentNotice();
        RefreshDocumentPage();
        OnPageNavigated();
    }

    private void ClearDocumentNotice()
    {
        _notice = null;
        _noticeName = null;
        RefreshDocumentNotice();
    }

    private void RestoreDocumentNotice(Guid documentId)
    {
        _notice = _failedOpens.GetValueOrDefault(documentId);
        _noticeName = null;
        RefreshDocumentNotice();
    }

    private void RefreshDocumentNotice()
    {
        if (_notice is not { } state)
        {
            Notice = null;
            return;
        }

        var notice = DocumentPresentation.Notice(state.Key, state.RequiredBytes, Text);
        Notice = state.Path is null && state.Key == nameof(DocumentErrorCode.IndexStorageFailed)
            ? notice with { Action = null } : notice;
    }

    private void RefreshDocumentPage()
    {
        OnPropertyChanged(nameof(OpenDocument));
        Card = OpenDocument?.Item is { } item ? CreateCard(item) : null;
        UpdateSemanticDocument();
        NotifySemanticProgress();
        OnPropertyChanged(nameof(ShowCard));
        RefreshSearchDocument();
        NotifyDocumentCommands();
    }

    private void UpdateSemanticDocument(bool approved = false)
    {
        var document = OpenDocument?.Item?.Document;
        (Guid Id, DateTimeOffset? IndexedAt)? selected = document is { IndexState: IndexState.Ready }
            ? (document.DocumentId, document.IndexedAtUtc) : null;
        if (selected == _semanticDocument)
        {
            return;
        }

        CancelSemanticIndexing();
        _semanticDocument = selected;
        if (selected is { } next)
        {
            if (_semanticIndex is null && _services.GetService<SemanticIndex>() is { } semantic)
            {
                _semanticIndex = semantic;
                semantic.RepairRequested += OnRepairRequested;
            }
            var request = new CancellationTokenSource();
            _semanticCancellation = request;
            var progress = new System.Progress<Progress>(value =>
            {
                if (ReferenceEquals(_semanticCancellation, request) && value.IsSemantic)
                {
                    _remaining = value.EstimatedRemaining;
                    _semanticFraction = value.Fraction;
                    NotifySemanticProgress();
                }
            });
            var work = RunSemanticIndexingAsync(next.Id, progress, approved || CpuBuild, request);
            _semanticWork = _semanticWork.IsCompleted ? work : Task.WhenAll(_semanticWork, work);
        }
    }

    private async Task RunSemanticIndexingAsync(Guid documentId, IProgress<Progress> progress, bool allowCpu, CancellationTokenSource request)
    {
        try
        {
            var outcome = await Task.Run(() => Documents.BuildSemanticIndexAsync(documentId, progress, allowCpu, request.Token), request.Token);
            if (ReferenceEquals(_semanticCancellation, request) && outcome?.NeedsCpuApproval == true && CpuAsk)
                ShowCpuPrompt = true;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("Semantic indexing stopped ({0}).", exception.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(_semanticCancellation, request))
            {
                _semanticCancellation = null;
                _semanticFraction = null;
                NotifySemanticProgress();
            }

            request.Dispose();
        }
    }

    [RelayCommand]
    private void CancelSemanticIndexing()
    {
        ShowCpuPrompt = false;
        _remaining = null;
        var request = _semanticCancellation;
        _semanticCancellation = null;
        request?.Cancel();
        _semanticFraction = null;
        NotifySemanticProgress();
    }

    private void NotifySemanticProgress()
    {
        OnPropertyChanged(nameof(ShowSemanticIndexProgress));
        OnPropertyChanged(nameof(SemanticIndexProgress));
    }

    private DocumentCard CreateCard(DocumentListItem item)
    {
        var document = item.Document;
        var details = new List<SettingsRow> { new(Text["DocumentSize"], DocumentRow.FormatSize(document.SizeBytes, Text)) };
        if (document.Format == FileFormat.Pdf && document.Metadata.PageCount is int pages)
        {
            details.Add(new(Text["DocumentPages"], pages.ToString("N0", Text.Culture)));
        }

        AddMetadata("DocumentTitle", document.Metadata.Title);
        AddMetadata("DocumentAuthor", document.Metadata.Author);
        if (document.IndexedAtUtc is { } indexed)
        {
            details.Add(new(Text["IndexedAt"], TimeZoneInfo.ConvertTime(indexed, _clock.LocalTimeZone).ToString("g", Text.Culture)));
        }

        details.Add(new(Text["DocumentState"], Text[document.IndexState == IndexState.Ready ? "StateReady" :
            document.IndexState == IndexState.None ? "NotIndexed" : document.IndexState.ToString()]));
        string? stateWarning = document.IndexState switch
        {
            IndexState.Stale => Text["StaleBanner"],
            IndexState.Failed when !_failedOpens.ContainsKey(document.DocumentId) => Text["UnfinishedIndexingBanner"],
            _ => null
        };
        string? extractionWarning = _warnings.TryGetValue(document.DocumentId, out var stored) && stored.Hash == document.ContentSha256
            ? DocumentPresentation.FormatWarnings(stored.Warnings, Text) : null;
        var warnings = new[] { stateWarning, item.SourceExists ? null : Text["SourceMissingBanner"], extractionWarning }.OfType<string>();
        string warning = string.Join(Environment.NewLine, warnings);
        return new(document.FilePath, details, warning.Length == 0 ? null : warning,
            item.SourceExists && document.IndexState != IndexState.Building,
            item.SourceExists && document.IndexState is IndexState.Stale or IndexState.Failed && stateWarning is not null);

        void AddMetadata(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                details.Add(new(Text[key], value));
            }
        }
    }

    private void NotifyDocumentCommands()
    {
        OnPropertyChanged(nameof(CanCancelIndexing));
        CancelIndexingCommand.NotifyCanExecuteChanged();
        ReindexCommand.NotifyCanExecuteChanged();
        DeleteIndexCommand.NotifyCanExecuteChanged();
        HandleNoticeActionCommand.NotifyCanExecuteChanged();
        EscapeCommand.NotifyCanExecuteChanged();
    }

    private sealed record NoticeState(string Key, long? RequiredBytes, string? Path, bool Force);

    private sealed record ConfirmationState(string Title, string Description, string Action, object[] Arguments)
    {
        public TaskCompletionSource<bool> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class LatestProgress : IProgress<Progress>
    {
        private Progress _value = new(IndexingStage.Hashing, 0);
        private int _pages;

        public Progress Value => Volatile.Read(ref _value);
        public int? Pages => Volatile.Read(ref _pages) is > 0 and var pages ? pages : null;

        public void Report(Progress value)
        {
            if (value is { Unit: IndexingUnit.Pages, TotalUnits: > 0 and <= int.MaxValue })
            {
                Volatile.Write(ref _pages, (int)value.TotalUnits.Value);
            }

            Volatile.Write(ref _value, value);
        }
    }
}
