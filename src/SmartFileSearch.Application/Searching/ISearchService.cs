using System.Diagnostics;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.History;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Infrastructure.Storage;

namespace SmartFileSearch.Application.Searching;

public interface ISearchService
{
    /// <summary>Searches a ready index. A corrupt index is marked Stale and returned as IndexNotReady,
    /// both when corruption is detected and on subsequent calls. Temporary index access failures return IndexUnavailable.</summary>
    Task<SearchOutcome> SearchAsync(Guid documentId, SearchQuery query, bool recordHistory,
        CancellationToken cancellationToken);

    Task<SearchOutcome> SearchAsync(Guid documentId, SearchQuery query, CancellationToken cancellationToken) =>
        SearchAsync(documentId, query, recordHistory: true, cancellationToken);

    Task RecordHistoryAsync(Guid documentId, SearchQuery query, CancellationToken cancellationToken);
}

public enum SearchStatus { Succeeded, DocumentNotFound, IndexNotReady, IndexUnavailable, Cancelled }

public sealed record SearchOutcome(SearchStatus Status, SearchResponse? Response = null, DocumentRecord? Document = null);

internal sealed class SearchService : ISearchService, IDisposable
{
    private readonly IDocumentLibrary _library;
    private readonly ISearchEngine _engine;
    private readonly IQueryHistory _history;
    private readonly ISettingsStore _settings;
    private readonly SqliteDocumentRegistry _registry;
    private AppSettings? _cachedSettings;

    public SearchService(IDocumentLibrary library, ISearchEngine engine, IQueryHistory history,
        ISettingsStore settings, SqliteDocumentRegistry registry)
    {
        _library = library;
        _engine = engine;
        _history = history;
        _settings = settings;
        _registry = registry;
        _settings.Changed += OnSettingsChanged;
    }

    public void Dispose() => _settings.Changed -= OnSettingsChanged;

    public async Task<SearchOutcome> SearchAsync(Guid documentId, SearchQuery query, bool recordHistory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        try
        {
            return await Task.Run(() => SearchCoreAsync(documentId, query, recordHistory, cancellationToken), cancellationToken)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new SearchOutcome(SearchStatus.Cancelled);
        }
    }

    private async Task<SearchOutcome> SearchCoreAsync(Guid documentId, SearchQuery query, bool recordHistory,
        CancellationToken cancellationToken)
    {
        var document = await _library.GetAsync(documentId, cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return new SearchOutcome(SearchStatus.DocumentNotFound);
        }

        if (document.IndexState != IndexState.Ready)
        {
            return new SearchOutcome(SearchStatus.IndexNotReady, Document: document);
        }

        SearchResponse response;
        try
        {
            response = await _engine.SearchAsync(documentId, query, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (DocumentLibrary.IsCorruptIndex(exception))
        {
            var stale = document with { IndexState = IndexState.Stale };
            await _registry.TrySaveAsync(stale, document, CancellationToken.None).ConfigureAwait(false);
            return new SearchOutcome(SearchStatus.IndexNotReady, Document: stale);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new SearchOutcome(SearchStatus.IndexUnavailable, Document: document);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (recordHistory)
        {
            await RecordHistoryAsync(documentId, query, cancellationToken).ConfigureAwait(false);
        }

        return new SearchOutcome(SearchStatus.Succeeded, response, document);
    }

    public async Task RecordHistoryAsync(Guid documentId, SearchQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(query.Text))
        {
            return;
        }

        try
        {
            if ((await GetSettingsAsync(cancellationToken).ConfigureAwait(false)).HistoryEnabled)
            {
                // The history store coalesces consecutive duplicates in the write transaction.
                await _history.AddAsync(new QueryHistoryItem(query.Text, query.Mode, documentId, DateTimeOffset.UtcNow),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("Could not record search history: {0}", exception.GetType().Name);
        }
    }

    private async Task<AppSettings> GetSettingsAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _cachedSettings) is { } cached)
        {
            return cached;
        }

        var loaded = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        return Interlocked.CompareExchange(ref _cachedSettings, loaded, null) ?? loaded;
    }

    private void OnSettingsChanged(object? sender, AppSettings settings) =>
        Volatile.Write(ref _cachedSettings, settings);
}
