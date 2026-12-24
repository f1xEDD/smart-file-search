using System.Diagnostics;
using Avalonia.Input.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Application.Preview;

namespace SmartFileSearch.Desktop;

public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _activePreview;
    private readonly HashSet<Task> _previewWork = [];

    // Closing the window must also drain cancelled native renders, which cannot stop mid-call.
    internal void TrackPreviewWork(Task work)
    {
        _previewWork.RemoveWhere(task => task.IsCompleted);
        var observed = ObservePreviewAsync(work);
        if (!observed.IsCompleted) _previewWork.Add(observed);
    }

    private static async Task ObservePreviewAsync(Task work)
    {
        try { await work.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            Trace.TraceWarning("Preview work failed ({0}).", exception.GetType().Name);
        }
    }

    private Fragment? _steppedFragment;
    private Fragment? _previousFragment;
    private Fragment? _nextFragment;
    private Guid? _sourceOpenErrorDocument;
    private long _previewVersion;
    private CancellationTokenSource? _copyConfirmation;

    [ObservableProperty]
    public partial bool PreviewCopied { get; private set; }

    public PreviewPassage? PreviousPreview => Present(_previousFragment);
    public PreviewPassage? NextPreview => Present(_nextFragment);
    public PreviewPassage? SteppedPreview => Present(_steppedFragment);
    public string? PreviewLocation => SteppedPreview?.Location ?? SelectedResult?.Location;
    public bool CanReturnToResult => _steppedFragment is not null;
    public bool ShowSourceOpenError => _sourceOpenErrorDocument is Guid id && id == _openDocumentId;
    public string? OpenSourceToolTip => ShowSourceMissing ? Text["PreviewSourceUnavailable"] : null;

    private PreviewPassage? Present(Fragment? fragment) =>
        fragment is not null && OpenDocument?.Item?.Document is { } document
            ? new(fragment.Text, ResultRow.FormatLocation(fragment.Location, fragment.SectionPath, document.Format, Text))
            : null;

    private bool CanStepPrevious() => _previousFragment is not null;
    private bool CanStepNext() => _nextFragment is not null;
    private bool CanCopyPreview() => SelectedResult is not null && _windowOwner?.Clipboard is not null;
    private bool CanOpenSource() => ShowDocument && !ShowProgress && !HasDocumentConfirmation &&
        OpenDocument?.Item is { SourceExists: true } && _windowOwner is not null;

    [RelayCommand(CanExecute = nameof(CanStepPrevious))]
    private void StepPrevious() => SetPreview(_previousFragment);

    [RelayCommand(CanExecute = nameof(CanStepNext))]
    private void StepNext() => SetPreview(_nextFragment);

    [RelayCommand]
    private void BackToResult() => SetPreview(null);

    private SearchResult? _pendingCitation;
    private CancellationTokenSource? _sourceLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTextPreview))]
    public partial DocumentPreview? SourcePreview { get; private set; }

    [ObservableProperty]
    public partial bool SourceUnavailable { get; private set; }

    public bool ShowTextPreview => SourcePreview is null;

    [ObservableProperty]
    public partial bool SourceFailed { get; private set; }

    [ObservableProperty]
    public partial bool SourceEncrypted { get; private set; }

    private Task<DocumentPreview?>? _opening;

    internal void CloseSource()
    {
        SourcePreview = null;
        if (_sourceLoading is { } loading) TrackPreviewWork(ReleaseSourceAsync(loading));
        _sourceLoading = null;
        _opening = null;
    }

    private static async Task ReleaseSourceAsync(CancellationTokenSource loading)
    {
        using (loading) await loading.CancelAsync().ConfigureAwait(false);
    }

    private async Task LoadSourceAsync(SearchResult result, SearchResult? citation, long version)
    {
        if (OpenDocument?.Item?.Document is not { } document) return;
        string query = _resultsQuery?.Text ?? QueryText;
        var response = _searchOutcome?.Response;
        try
        {
            DocumentPreview? preview = null;
            if (_opening is { } opening)
            {
                var cached = await opening;
                if (version != _previewVersion) return;
                var lifetime = _sourceLoading!.Token;
                if (cached is not null && await Task.Run(() => cached.IsCurrent(document), lifetime))
                {
                    if (version != _previewVersion) return;
                    preview = await Task.Run(() => cached.SelectAsync(query, result, citation, response, lifetime), lifetime);
                    if (version != _previewVersion) return;
                    _opening = Task.FromResult<DocumentPreview?>(preview);
                }
            }
            if (version != _previewVersion) return;
            if (preview is null)
            {
                CloseSource();
                var cancellation = new CancellationTokenSource();
                _sourceLoading = cancellation;
                _opening = DocumentPreview.OpenAsync(document, query, result, citation, response, DataDirectory, _sourceLoading.Token);
                preview = await _opening;
            }
            if (version != _previewVersion) return;
            SourcePreview = preview;
            SourceUnavailable = preview is null;
            if (preview is not null) await preview.Completion;
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (version != _previewVersion) return;
            CloseSource();
            SourceEncrypted = error is PreviewException { Encrypted: true };
            SourceFailed = !SourceEncrypted;
        }
    }

    private void SetPreview(Fragment? fragment, SearchResult? citation = null)
    {
        var result = SelectedResult?.Result;
        CancelPreview(keepSource: result is not null || _searchOutcome is not null);
        if (fragment is not null && result?.FragmentIds.Contains(fragment.FragmentId) == true)
        {
            fragment = null;
        }

        SourceUnavailable = SourceFailed = SourceEncrypted = false;
        if (result is not null && fragment is null)
            TrackPreviewWork(LoadSourceAsync(result, citation, _previewVersion));
        else SourcePreview = null;

        var oldFragment = _steppedFragment;
        _steppedFragment = fragment;
        _previousFragment = oldFragment is not null && oldFragment.FragmentId == fragment?.PrevId ? oldFragment : null;
        _nextFragment = oldFragment is not null && oldFragment.FragmentId == fragment?.NextId ? oldFragment : null;
        NotifyPreviewPresentation();

        if (result is not null && !result.FragmentIds.IsEmpty && _searchDocumentId is Guid documentId &&
            _searchOutcome?.Status != SearchStatus.IndexNotReady)
        {
            var cancellation = new CancellationTokenSource();
            _activePreview = cancellation;
            var current = LoadNeighboursAsync(documentId, result.FragmentIds[0], result.FragmentIds[^1], fragment,
                _previousFragment, _nextFragment, cancellation);
            TrackPreviewWork(current);
        }
    }

    private async Task LoadNeighboursAsync(Guid documentId, int firstId, int lastId, Fragment? main,
        Fragment? knownPrevious, Fragment? knownNext, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            var neighbours = await Task.Run(async () =>
            {
                var previousAnchor = main is null ? ReadAsync(firstId, token) : Task.FromResult(new FragmentReadOutcome(FragmentReadStatus.Found, main));
                var nextAnchor = main is null && firstId != lastId ? ReadAsync(lastId, token) : previousAnchor;
                var previous = LoadSideAsync(previousAnchor, before: true, knownPrevious, token);
                var next = LoadSideAsync(nextAnchor, before: false, knownNext, token);
                await Task.WhenAll(previous, next).ConfigureAwait(false);
                return (Previous: await previous.ConfigureAwait(false), Next: await next.ConfigureAwait(false));
            }, token);

            if (!ReferenceEquals(_activePreview, cancellation))
            {
                return;
            }

            if (neighbours.Previous.Status == FragmentReadStatus.IndexNotReady ||
                neighbours.Next.Status == FragmentReadStatus.IndexNotReady)
            {
                await ShowPreviewIndexNotReadyAsync(documentId, cancellation);
                return;
            }

            bool unavailable = neighbours.Previous.Status == FragmentReadStatus.IndexUnavailable ||
                neighbours.Next.Status == FragmentReadStatus.IndexUnavailable;
            _previousFragment = unavailable ? null : neighbours.Previous.Fragment;
            _nextFragment = unavailable ? null : neighbours.Next.Fragment;
            NotifyPreviewPresentation();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_activePreview, cancellation))
            {
                _activePreview = null;
            }

            cancellation.Dispose();
        }

        async Task<FragmentReadOutcome> LoadSideAsync(Task<FragmentReadOutcome> anchor, bool before, Fragment? known,
            CancellationToken token)
        {
            if (known is not null)
            {
                return new(FragmentReadStatus.Found, known);
            }

            var boundary = await anchor.ConfigureAwait(false);
            if (boundary.Status != FragmentReadStatus.Found)
            {
                return boundary;
            }

            return (before ? boundary.Fragment?.PrevId : boundary.Fragment?.NextId) is int id
                ? await ReadAsync(id, token).ConfigureAwait(false)
                : new(FragmentReadStatus.FragmentNotFound);
        }

        async Task<FragmentReadOutcome> ReadAsync(int id, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await _services.GetRequiredService<IFragmentService>()
                    .GetFragmentAsync(documentId, id, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
            {
                Trace.TraceWarning("Could not load preview fragment: {0}", exception.GetType().Name);
                return new(FragmentReadStatus.FragmentNotFound);
            }
        }
    }

    private async Task ShowPreviewIndexNotReadyAsync(Guid documentId, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        DocumentListItem? updated = null;
        try
        {
            var documents = await Task.Run(() => Documents.ListAsync(token), token);
            updated = documents.FirstOrDefault(item => item.Document.DocumentId == documentId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
        {
            Trace.TraceWarning("Document list refresh failed: {0}", exception.GetType().Name);
        }

        if (!ReferenceEquals(_activePreview, cancellation))
        {
            return;
        }

        CancelSearch();
        _searchOutcome = new(SearchStatus.IndexNotReady);
        _resultsQuery = null;
        _previousFragment = null;
        _nextFragment = null;
        if (updated is not null && OpenDocument?.Item is { } current)
        {
            _documents = _documents.Replace(current, updated);
            RefreshDocuments();
        }

        NotifyPreviewPresentation();
        NotifySearchPresentation();
    }

    private void CancelPreview(bool keepSource = false)
    {
        if (!keepSource) CloseSource();
        _previewVersion++;
        var cancellation = _activePreview;
        _activePreview = null;
        cancellation?.Cancel();
        _copyConfirmation?.Cancel();
        PreviewCopied = false;
    }

    private void NotifyPreviewPresentation()
    {
        OnPropertyChanged(nameof(PreviousPreview));
        OnPropertyChanged(nameof(NextPreview));
        OnPropertyChanged(nameof(SteppedPreview));
        OnPropertyChanged(nameof(PreviewLocation));
        OnPropertyChanged(nameof(CanReturnToResult));
        StepPreviousCommand.NotifyCanExecuteChanged();
        StepNextCommand.NotifyCanExecuteChanged();
        CopyPreviewCommand.NotifyCanExecuteChanged();
    }

    private static string FormatFragment(string text, string name, string location)
    {
        string newline = Environment.NewLine;
        return $"{text.ReplaceLineEndings(newline)}{newline}{newline}{name} · {location}";
    }

    internal void CopyFragment(ResultRow row)
    {
        if (OpenDocument is { } document)
            _ = CopyTextAsync(FormatFragment(row.Result.Text, document.Name, row.Location));
    }

    internal async Task<bool> CopyTextAsync(string text, CancellationToken cancellationToken = default)
    {
        long version = _previewVersion;
        try
        {
            if (_windowOwner?.Clipboard is not { } clipboard) return false;
            await clipboard.SetTextAsync(text);
            return version == _previewVersion && !cancellationToken.IsCancellationRequested;
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("Clipboard write failed: {0}", exception.GetType().Name);
            if (version == _previewVersion && !cancellationToken.IsCancellationRequested)
                StatusKey = "PreviewCopyFailed";
            return false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCopyPreview))]
    private async Task CopyPreviewAsync(CancellationToken cancellationToken)
    {
        if (SelectedResult is not { } result || OpenDocument is not { } document)
        {
            return;
        }

        var preview = SteppedPreview ?? new PreviewPassage(result.Result.Text, result.Location);
        if (await CopyTextAsync(FormatFragment(preview.Text, document.Name, preview.Location), cancellationToken))
        {
            _copyConfirmation?.Cancel();
            var confirmation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _copyConfirmation = confirmation;
            PreviewCopied = true;
            _ = ClearCopyConfirmationAsync(confirmation);
        }
    }

    private async Task ClearCopyConfirmationAsync(CancellationTokenSource confirmation)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), _clock, confirmation.Token);
        }
        catch (OperationCanceledException) when (confirmation.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_copyConfirmation, confirmation))
            {
                _copyConfirmation = null;
                PreviewCopied = false;
            }

            confirmation.Dispose();
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenSource))]
    private async Task OpenSourceAsync(CancellationToken cancellationToken)
    {
        if (_windowOwner is not { } owner || OpenDocument?.Item is not { SourceExists: true } item)
        {
            return;
        }

        var document = item.Document;
        _sourceOpenErrorDocument = null;
        OnPropertyChanged(nameof(ShowSourceOpenError));
        try
        {
            string? localPath = await Task.Run(() => DocumentLibrary.TryGetExistingSourcePath(document.FilePath), cancellationToken);
            if (localPath is null)
            {
                var current = _documents.FirstOrDefault(entry => entry.Document.DocumentId == document.DocumentId &&
                    entry.Document.FilePath == document.FilePath);
                if (current is not null)
                {
                    _documents = _documents.SetItem(_documents.IndexOf(current), current with { SourceExists = false });
                    RefreshDocuments();
                }

                return;
            }

            if (_openDocumentId != document.DocumentId || !CanOpenSource() || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (await _services.GetRequiredService<ISourceLauncher>().OpenAsync(owner, localPath, cancellationToken))
            {
                return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("Could not open source file: {0}", exception.GetType().Name);
        }

        if (_openDocumentId == document.DocumentId && !cancellationToken.IsCancellationRequested)
        {
            _sourceOpenErrorDocument = document.DocumentId;
            OnPropertyChanged(nameof(ShowSourceOpenError));
        }
    }
}

public sealed record PreviewPassage(string Text, string Location);
