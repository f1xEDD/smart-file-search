using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.History;
using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Desktop;

public sealed partial class MainWindowViewModel
{
    private static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(250);
    private ISearchService Search => _services.GetRequiredService<ISearchService>();
    private Guid? _searchDocumentId;
    private CancellationTokenSource? _activeSearch;
    private Task _searchWork = Task.CompletedTask;
    private Task _historyWork = Task.CompletedTask;
    private SearchOutcome? _searchOutcome;
    private SearchQuery? _resultsQuery;
    private (Guid DocumentId, string Text, SearchMode Mode)? _recordedQuery;
    private bool _changingQuery;
    private SearchMode _mode;
    private SearchSensitivity _sensitivity;
    private int _resultCount;

    [ObservableProperty]
    public partial string QueryText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPreviewPrompt))]
    public partial ResultRow? SelectedResult { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<ResultRow> Results { get; private set; } = [];

    [ObservableProperty]
    private partial bool Searching { get; set; }

    public bool CanSearch => ShowDocument && !ShowProgress &&
        OpenDocument?.Item?.Document.IndexState == IndexState.Ready &&
        _searchOutcome?.Status != SearchStatus.IndexNotReady;
    public bool ShowSearchResults => ShowDocument && !ShowProgress &&
        (CanSearch && !string.IsNullOrWhiteSpace(QueryText) || _searchOutcome?.Status == SearchStatus.IndexNotReady);
    public bool ShowDocumentDetails => ShowCard && !ShowSearchResults;
    public bool ShowSearchPrompt => CanSearch && !ShowSearchResults;
    public bool CanClearQuery => ShowDocument && !ShowProgress && QueryText.Length != 0;
    public bool SearchSmart => _mode == SearchMode.Smart;
    public bool SearchExact => !SearchSmart;
    public bool SearchLow => _sensitivity == SearchSensitivity.Low;
    public bool SearchMedium => _sensitivity == SearchSensitivity.Medium;
    public bool SearchHigh => _sensitivity == SearchSensitivity.High;
    public bool SearchTen => _resultCount == 10;
    public bool SearchTwenty => _resultCount == 20;
    public bool SearchFifty => _resultCount == 50;
    public string SearchModeNote => Text[SearchSmart ? "SmartModeNote" : "ExactModeNote"];
    public bool ShowSourceMissing => OpenDocument?.Item is { SourceExists: false };
    public bool ShowPreviewPrompt => SelectedResult is null;
    public bool HasResults => Results.Count > 0 && _searchOutcome?.Status != SearchStatus.IndexNotReady;
    public string? ResultsSummary => _searchOutcome?.Response is { } response && HasResults
        ? Text.Format(ResultsCountKey(Results.Count), Results.Count, response.Diagnostics.Total.TotalMilliseconds)
        : null;
    public IReadOnlyList<SearchNoticeLine> SearchNotices => _searchOutcome?.Response?.Notices
        .Select(notice => notice.Code switch
        {
            QueryNoticeCode.Truncated => new SearchNoticeLine(
                Text.Format("SearchTruncated", notice.Args.IsEmpty ? "64" : notice.Args[0]), IsBanner: true),
            QueryNoticeCode.TypoCorrected => new SearchNoticeLine(Text["SearchTypo"]),
            QueryNoticeCode.UnknownSyntax => new SearchNoticeLine(Text["SearchSyntax"]),
            _ => null
        }).OfType<SearchNoticeLine>().Distinct().ToArray() ?? [];
    public bool ShowIndexWarning => !Searching &&
        _searchOutcome?.Status is SearchStatus.IndexNotReady or SearchStatus.IndexUnavailable;
    public string? SearchMessageTitle => Searching ? Text["Searching"] : _searchOutcome?.Status switch
    {
        SearchStatus.IndexNotReady => Text["SearchRecreateIndex"],
        SearchStatus.IndexUnavailable => Text["SearchUnavailable"],
        SearchStatus.DocumentNotFound => Text["SearchDocumentMissing"],
        SearchStatus.Cancelled => Text["SearchCancelled"],
        SearchStatus.Succeeded when IsEmptyResponse => Text["SearchPrompt"],
        SearchStatus.Succeeded when !HasResults => Text["SearchNoResults"],
        _ => null
    };
    public string? SearchMessageDetail => Searching ? null : _searchOutcome?.Status switch
    {
        SearchStatus.IndexNotReady when Card?.CanReindex != true => Text["SearchRecreateIndexSourceMissingDetail"],
        SearchStatus.IndexNotReady => Text["SearchRecreateIndexDetail"],
        SearchStatus.IndexUnavailable => Text["SearchUnavailableDetail"],
        SearchStatus.DocumentNotFound => Text["SearchDocumentMissingDetail"],
        SearchStatus.Succeeded when IsEmptyResponse => Text["SearchPromptDetail"],
        SearchStatus.Succeeded when !HasResults => Text[SearchLow ? "SearchNoResultsLowDetail" : "SearchNoResultsDetail"],
        _ => null
    };
    public string? SearchActionLabel => Searching ? null : _searchOutcome?.Status switch
    {
        SearchStatus.IndexNotReady when Card?.CanReindex == true => Text["Reindex"],
        SearchStatus.IndexUnavailable => Text["Retry"],
        SearchStatus.Succeeded when !HasResults && !IsEmptyResponse && !SearchLow => Text["SearchLowerSensitivity"],
        _ => null
    };
    private bool IsEmptyResponse => _searchOutcome?.Response?.Notices.Any(notice =>
        notice.Code is QueryNoticeCode.EmptyQuery or QueryNoticeCode.StopWordsOnly) == true;

    private string ResultsCountKey(int count)
    {
        if (!IsRussian)
        {
            return count == 1 ? "SearchResultOne" : "SearchResultMany";
        }

        return (count % 100 is >= 11 and <= 14 ? 0 : count % 10) switch
        {
            1 => "SearchResultOne",
            >= 2 and <= 4 => "SearchResultFew",
            _ => "SearchResultMany"
        };
    }

    partial void OnQueryTextChanged(string value)
    {
        CancelAnswer();
        if (!_changingQuery)
        {
            StartSearch(debounce: true);
        }
    }

    partial void OnSearchingChanged(bool value) => NotifySearchPresentation();

    partial void OnSelectedResultChanged(ResultRow? oldValue, ResultRow? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
            if (_resultsQuery is { } query && _searchDocumentId is Guid documentId)
            {
                RecordQuery(documentId, query);
            }
        }

        SetPreview(null, _pendingCitation);
    }

    [RelayCommand]
    private void ClearQuery() => QueryText = string.Empty;

    internal void SubmitQuery()
    {
        if (CanSearch && !string.IsNullOrWhiteSpace(QueryText))
        {
            StartSearch(recordHistoryOnSuccess: true);
            StartAnswer();
        }
    }

    [RelayCommand]
    private void ChangeSearchMode(SearchMode mode)
    {
        if (mode != _mode)
        {
            _mode = mode;
            StartSearch();
        }
    }

    internal void ToggleSearchMode() => ChangeSearchMode(SearchSmart ? SearchMode.Exact : SearchMode.Smart);

    [RelayCommand]
    private void ChangeSearchSensitivity(SearchSensitivity sensitivity)
    {
        if (sensitivity != _sensitivity)
        {
            _sensitivity = sensitivity;
            StartSearch();
        }
    }

    [RelayCommand]
    private void ChangeSearchCount(string count)
    {
        int parsed = int.Parse(count, CultureInfo.InvariantCulture);
        if (parsed != _resultCount)
        {
            _resultCount = parsed;
            StartSearch();
        }
    }

    [RelayCommand]
    private void UseRecentQuery(QueryHistoryItem item)
    {
        if (CanSearch)
        {
            _mode = item.Mode;
            SetQueryWithoutSearch(item.Query);
            StartSearch();
        }
    }

    [RelayCommand]
    private Task SearchActionAsync() => _searchOutcome?.Status switch
    {
        SearchStatus.IndexNotReady => ReindexAsync(),
        SearchStatus.IndexUnavailable => RetrySearch(),
        SearchStatus.Succeeded when !HasResults && !IsEmptyResponse && !SearchLow => LowerSensitivity(),
        _ => Task.CompletedTask
    };

    private Task RetrySearch()
    {
        StartSearch();
        return _searchWork;
    }

    private Task LowerSensitivity()
    {
        ChangeSearchSensitivity(SearchHigh ? SearchSensitivity.Medium : SearchSensitivity.Low);
        return _searchWork;
    }

    internal void MoveResult(int step)
    {
        if (Results.Count > 0)
        {
            int current = SelectedResult?.Index ?? (step > 0 ? -1 : Results.Count);
            SelectedResult = Results[Math.Clamp(current + step, 0, Results.Count - 1)];
        }
    }

    [RelayCommand]
    private void ToggleExplanation(ResultRow? row)
    {
        if (row is not null && Results.Contains(row))
        {
            SelectedResult = row;
            row.ExplanationOpen = !row.ExplanationOpen;
        }
    }

    private SearchQuery CurrentQuery() => new(QueryText, _mode, _sensitivity, _resultCount);

    private void StartSearch(bool debounce = false, bool recordHistoryOnSuccess = false)
    {
        if (CanSearch && !string.IsNullOrWhiteSpace(QueryText) && OpenDocument?.Item is { } item)
        {
            CancelSearch();
            var cancellation = new CancellationTokenSource();
            _activeSearch = cancellation;
            Searching = true;
            var previous = _searchWork;
            var current = RunSearchAsync(item, CurrentQuery(), debounce, recordHistoryOnSuccess, cancellation);
            _searchWork = previous.IsCompletedSuccessfully ? current : Task.WhenAll(previous, current);
        }
        else if (string.IsNullOrWhiteSpace(QueryText))
        {
            CancelSearch();
            ClearSearchResponse();
        }

        NotifySearchOptions();
        NotifySearchPresentation();
    }

    private void CancelSearch()
    {
        var cancellation = _activeSearch;
        _activeSearch = null;
        cancellation?.Cancel();
        Searching = false;
    }

    private void ClearSearchResponse()
    {
        CloseSource();
        _searchOutcome = null;
        _resultsQuery = null;
        SelectedResult = null;
        Results = [];
    }

    private async Task RunSearchAsync(DocumentListItem item, SearchQuery query, bool debounce, bool recordHistoryOnSuccess,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        Guid documentId = item.Document.DocumentId;
        try
        {
            if (debounce)
            {
                await Task.Delay(SearchDebounce, _clock, token);
            }

            var search = Search;
            var text = Text;
            var (outcome, available, rows) = await Task.Run(async () =>
            {
                var response = await search.SearchAsync(documentId, query, recordHistory: false, token)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return (response, DocumentLibrary.SourceExists(item.Document.FilePath),
                    ResultRow.CreateRows(response.Response, item.Document.Format, text));
            }, token);
            if (!ReferenceEquals(_activeSearch, cancellation))
            {
                return;
            }

            SelectedResult = null;
            _searchOutcome = outcome;
            _resultsQuery = outcome.Status == SearchStatus.Succeeded ? query : null;
            Results = ReferenceEquals(text, Text) ? rows :
                ResultRow.CreateRows(outcome.Response, item.Document.Format, Text);
            if (recordHistoryOnSuccess && outcome.Status == SearchStatus.Succeeded)
            {
                RecordQuery(documentId, query);
            }

            if (outcome.Status == SearchStatus.DocumentNotFound)
            {
                var documents = await Task.Run(() => Documents.ListAsync(token), token);
                if (!ReferenceEquals(_activeSearch, cancellation))
                {
                    return;
                }

                _documents = documents;
                if (!_documents.Any(document => document.Document.DocumentId == documentId))
                {
                    _openDocumentId = null;
                }

                RefreshDocuments();
                NotifyPageChanged();
                if (OpenDocument is null)
                {
                    StatusKey = "SearchDocumentMissing";
                }
            }
            else if (available != item.SourceExists || outcome.Document is { } changed && changed != item.Document)
            {
                var updated = item with { Document = outcome.Document ?? item.Document, SourceExists = available };
                int position = _documents.IndexOf(item);
                if (position >= 0)
                {
                    _documents = _documents.SetItem(position, updated);
                    RefreshDocuments();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("Search failed: {0}", exception.GetType().Name);
            if (ReferenceEquals(_activeSearch, cancellation))
            {
                ClearSearchResponse();
                _searchOutcome = new SearchOutcome(SearchStatus.IndexUnavailable);
            }
        }
        finally
        {
            if (ReferenceEquals(_activeSearch, cancellation))
            {
                _activeSearch = null;
                Searching = false;
                NotifySearchPresentation();
            }

            cancellation.Dispose();
        }
    }

    private void RecordQuery(Guid documentId, SearchQuery query)
    {
        var key = (documentId, query.Text, query.Mode);
        if (HistoryEnabled && _recordedQuery != key)
        {
            _recordedQuery = key;
            _historyWork = RecordQueryAsync(_historyWork, _pendingSave, documentId, query);
        }
    }

    private async Task RecordQueryAsync(Task previous, Task save, Guid documentId, SearchQuery query)
    {
        await previous;
        await save;
        await RunOperationAsync(async token =>
        {
            var history = await Task.Run(async () =>
            {
                await Search.RecordHistoryAsync(documentId, query, token).ConfigureAwait(false);
                return await _services.GetRequiredService<IQueryHistory>().ListAsync(token).ConfigureAwait(false);
            }, token);
            SetRecentQueries(history);
        }, "SearchHistoryFailed", CancellationToken.None);
    }

    private void SetRecentQueries(ImmutableArray<QueryHistoryItem> history)
    {
        _recentQueries = [.. history.Take(8)];
        OnPropertyChanged(nameof(RecentQueries));
        OnPropertyChanged(nameof(RecentQueryRows));
        OnPropertyChanged(nameof(NoRecentQueries));
    }

    private void SetQueryWithoutSearch(string text)
    {
        _changingQuery = true;
        QueryText = text;
        _changingQuery = false;
    }

    private void RefreshSearchDocument()
    {
        if (_searchDocumentId != _openDocumentId)
        {
            _sourceOpenErrorDocument = null;
            _searchDocumentId = _openDocumentId;
            _mode = _settings.DefaultMode;
            _sensitivity = _settings.DefaultSensitivity;
            _resultCount = _settings.MaxResults;
            _recordedQuery = null;
            SetQueryWithoutSearch(string.Empty);
            CancelSearch();
            ClearSearchResponse();
            NotifySearchOptions();
        }
        else if (_indexingRow is not null && _indexingRow.Id == _searchDocumentId)
        {
            _recordedQuery = null;
            SetQueryWithoutSearch(string.Empty);
            CancelSearch();
            ClearSearchResponse();
        }
        else if (OpenDocument?.Item?.Document.IndexState != IndexState.Ready &&
                 _searchOutcome?.Status is not (SearchStatus.IndexNotReady or SearchStatus.DocumentNotFound))
        {
            CancelAnswer();
            CancelSearch();
            ClearSearchResponse();
        }

        NotifySearchPresentation();
    }

    private void LocalizeSearchResults()
    {
        foreach (var row in Results)
        {
            row.Localize(Text);
        }

        NotifyPreviewPresentation();
        NotifySearchOptions();
        NotifySearchPresentation();
    }

    private void NotifySearchOptions()
    {
        OnPropertyChanged(nameof(SearchSmart));
        OnPropertyChanged(nameof(SearchExact));
        OnPropertyChanged(nameof(SearchLow));
        OnPropertyChanged(nameof(SearchMedium));
        OnPropertyChanged(nameof(SearchHigh));
        OnPropertyChanged(nameof(SearchTen));
        OnPropertyChanged(nameof(SearchTwenty));
        OnPropertyChanged(nameof(SearchFifty));
        OnPropertyChanged(nameof(SearchModeNote));
    }

    private void NotifySearchPresentation()
    {
        OnPropertyChanged(nameof(CanSearch));
        OnPropertyChanged(nameof(CanClearQuery));
        OnPropertyChanged(nameof(ShowSearchResults));
        OnPropertyChanged(nameof(ShowDocumentDetails));
        OnPropertyChanged(nameof(ShowSearchPrompt));
        OnPropertyChanged(nameof(ShowSourceMissing));
        OnPropertyChanged(nameof(ShowSourceOpenError));
        OnPropertyChanged(nameof(OpenSourceToolTip));
        OpenSourceCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ResultsSummary));
        OnPropertyChanged(nameof(SearchNotices));
        OnPropertyChanged(nameof(ShowIndexWarning));
        OnPropertyChanged(nameof(SearchMessageTitle));
        OnPropertyChanged(nameof(SearchMessageDetail));
        OnPropertyChanged(nameof(SearchActionLabel));
        OnPropertyChanged(nameof(CanAskAnswer));
        OnPropertyChanged(nameof(ShowAnswerBlock));
        OnPropertyChanged(nameof(ShowModelHint));
        EscapeCommand.NotifyCanExecuteChanged();
    }
}

public sealed record SearchNoticeLine(string Text, bool IsBanner = false);
