using System.Diagnostics;
using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.History;
using SmartFileSearch.Core.Search;
using Xunit;

namespace SmartFileSearch.IntegrationTests.ApplicationServices;

public sealed class SearchServiceTests
{
    private const string Source = "The coastal station records tide readings.";
    private static readonly SearchQuery Query = new("tide readings", SearchMode.Exact);

    [Fact]
    public async Task SearchAsync_RecordingDisabled_ReturnsResultsWithoutWritingHistory()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string path = await fixture.WriteTextAsync("tides.txt", Source, token);
        Guid id = (await fixture.Documents.OpenOrIndexAsync(path, new(), null, token)).Document!.DocumentId;
        var history = fixture.Services.GetRequiredService<IQueryHistory>();

        var live = await fixture.Search.SearchAsync(id, Query, recordHistory: false, token);

        Assert.Equal(SearchStatus.Succeeded, live.Status);
        Assert.NotEmpty(live.Response!.Results);
        Assert.Empty(await history.ListAsync(token));
        Assert.Equal(SearchStatus.Succeeded, (await fixture.Search.SearchAsync(id, Query, token)).Status);
        Assert.Single(await history.ListAsync(token));
    }

    [Fact]
    public async Task RecordHistoryAsync_RepeatedQueryAndDisabledHistory_CoalescesByDocumentModeAndText()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var history = fixture.Services.GetRequiredService<IQueryHistory>();
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        var smart = Query with { Mode = SearchMode.Smart };

        await fixture.Search.RecordHistoryAsync(first, Query, token);
        await fixture.Search.RecordHistoryAsync(first, Query, token);
        await fixture.Search.RecordHistoryAsync(first, smart, token);
        await fixture.Search.RecordHistoryAsync(second, smart, token);
        await fixture.Search.RecordHistoryAsync(second, new(" "), token);
        await fixture.Services.GetRequiredService<ISettingsStore>().SaveAsync(new AppSettings(HistoryEnabled: false), token);
        await fixture.Search.RecordHistoryAsync(second, new("other"), token);

        Assert.Collection(await history.ListAsync(token),
            item => Assert.Equal((Query.Text, SearchMode.Smart, (Guid?)second), (item.Query, item.Mode, item.DocumentId)),
            item => Assert.Equal((Query.Text, SearchMode.Smart, (Guid?)first), (item.Query, item.Mode, item.DocumentId)),
            item => Assert.Equal((Query.Text, SearchMode.Exact, (Guid?)first), (item.Query, item.Mode, item.DocumentId)));
    }

    [Fact]
    public async Task SearchAsync_HistoryDisabledThenDocumentDeleted_KeepsOnlyEnabledNonEmptySearch()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string path = await fixture.WriteTextAsync("tides.txt", Source, token);
        var index = await fixture.Documents.OpenOrIndexAsync(path, new(), null, token);
        Guid id = index.Document!.DocumentId;
        var store = fixture.Services.GetRequiredService<ISettingsStore>();
        var history = fixture.Services.GetRequiredService<IQueryHistory>();

        var successful = await fixture.Search.SearchAsync(id, Query, token);
        Assert.Equal(SearchStatus.Succeeded, successful.Status);
        Assert.NotEmpty(successful.Response!.Results);
        Assert.Equal(SearchStatus.Succeeded, (await fixture.Search.SearchAsync(id, new SearchQuery(" "), token)).Status);
        await store.SaveAsync(new AppSettings(HistoryEnabled: false), token);
        Assert.Equal(SearchStatus.Succeeded,
            (await fixture.Search.SearchAsync(id, new SearchQuery("station", SearchMode.Smart), token)).Status);
        Assert.Equal(id, Assert.Single(await fixture.Documents.ListAsync(token)).Document.DocumentId);
        await fixture.Documents.DeleteAsync(id, token);

        Assert.Null(await fixture.Documents.GetAsync(id, token));
        Assert.False(Directory.Exists(fixture.Paths.GetIndexDirectory(id)));
        Assert.True(File.Exists(path));
        Assert.Equal(SearchStatus.DocumentNotFound, (await fixture.Search.SearchAsync(id, Query, token)).Status);
        var entry = Assert.Single(await history.ListAsync(token));
        Assert.Equal((Query.Text, Query.Mode, id), (entry.Query, entry.Mode, entry.DocumentId));
    }

    [Fact]
    public async Task SearchAsync_CorruptedIndex_ReturnsFailureAndPersistsStale()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = new FailingEngine(new DocumentProcessingException(DocumentErrorCode.CorruptedIndex, "Synthetic corrupt reader."));
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton<ISearchEngine>(engine));
        string path = await fixture.WriteTextAsync("tides.txt", Source, token);
        var index = await fixture.Documents.OpenOrIndexAsync(path, new(), null, token);
        Guid id = index.Document!.DocumentId;

        var broken = await fixture.Search.SearchAsync(id, Query, token);

        Assert.Equal(SearchStatus.IndexNotReady, broken.Status);
        Assert.Null(broken.Response);
        Assert.Equal(IndexState.Stale, broken.Document!.IndexState);
        Assert.Equal(broken.Document, await fixture.Documents.GetAsync(id, token));
        Assert.Equal(broken, await fixture.Search.SearchAsync(id, Query, token));
        Assert.Empty(await fixture.Services.GetRequiredService<IQueryHistory>().ListAsync(token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SearchAsync_EngineIoFailure_ReturnsIndexUnavailableAndKeepsReadyRecord(bool accessDenied)
    {
        var token = TestContext.Current.CancellationToken;
        var engine = new FailingEngine(accessDenied
            ? new UnauthorizedAccessException("Synthetic index access failure.")
            : new IOException("Synthetic index read failure."));
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton<ISearchEngine>(engine));
        string path = await fixture.WriteTextAsync("tides.txt", Source, token);
        var ready = (await fixture.Documents.OpenOrIndexAsync(path, new(), null, token)).Document!;
        Assert.Equal(IndexState.Ready, ready.IndexState);

        var outcome = await fixture.Search.SearchAsync(ready.DocumentId, Query, token);

        Assert.Equal(SearchStatus.IndexUnavailable, outcome.Status);
        Assert.Null(outcome.Response);
        Assert.Equal(ready, outcome.Document);
        Assert.Equal(ready, await fixture.Documents.GetAsync(ready.DocumentId, token));
        Assert.Empty(await fixture.Services.GetRequiredService<IQueryHistory>().ListAsync(token));
    }

    [Fact]
    public async Task SearchAsync_MissingCommitFile_ReturnsStaleOnFirstAndSubsequentCalls()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string path = await fixture.WriteTextAsync("tides.txt", Source, token);
        Guid id = (await fixture.Documents.OpenOrIndexAsync(path, new(), null, token)).Document!.DocumentId;
        string commit = Assert.Single(Directory.EnumerateFiles(fixture.Paths.GetIndexDirectory(id), "segments_*"));
        File.Move(commit, Path.Combine(fixture.Paths.DataDirectory, Path.GetFileName(commit)));

        var first = await fixture.Search.SearchAsync(id, Query, token);
        var second = await fixture.Search.SearchAsync(id, Query, token);

        Assert.Equal(SearchStatus.IndexNotReady, first.Status);
        Assert.Equal(IndexState.Stale, first.Document?.IndexState);
        Assert.Null(first.Response);
        Assert.Equal(first, second);
        Assert.Equal(first.Document, await fixture.Documents.GetAsync(id, token));
    }

    [Fact]
    public async Task SearchAsync_FailingHistoryAndSettingsChanges_KeepsResultsAndUsesCachedSettings()
    {
        var token = TestContext.Current.CancellationToken;
        var settings = new CountingSettings();
        var history = new FailingHistory();
        using var fixture = new ApplicationTestLibrary(services =>
        {
            services.AddSingleton<ISettingsStore>(settings);
            services.AddSingleton<IQueryHistory>(history);
        });
        string path = await fixture.WriteTextAsync("tides.txt", Source, token);
        Guid id = (await fixture.Documents.OpenOrIndexAsync(path, new(), null, token)).Document!.DocumentId;

        var first = await fixture.Search.SearchAsync(id, Query, token);
        var second = await fixture.Search.SearchAsync(id, Query, token);
        await settings.SaveAsync(new AppSettings(HistoryEnabled: false), token);
        var third = await fixture.Search.SearchAsync(id, Query, token);

        Assert.All(new[] { first, second, third }, outcome =>
        {
            Assert.Equal(SearchStatus.Succeeded, outcome.Status);
            Assert.NotEmpty(outcome.Response!.Results);
        });
        Assert.Equal(1, settings.Loads);
        Assert.Equal(2, history.Writes);
    }

    private sealed class CountingSettings : ISettingsStore
    {
        public int Loads { get; private set; }
        public event EventHandler<AppSettings>? Changed;

        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken)
        {
            Loads++;
            return Task.FromResult(new AppSettings());
        }

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
        {
            Changed?.Invoke(this, settings);
            return Task.CompletedTask;
        }
    }

    private sealed class FailingHistory : IQueryHistory
    {
        public int Writes { get; private set; }

        public Task AddAsync(QueryHistoryItem item, CancellationToken cancellationToken)
        {
            Writes++;
            throw new IOException("Synthetic query history write failure.");
        }

        public Task<ImmutableArray<QueryHistoryItem>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult(ImmutableArray<QueryHistoryItem>.Empty);

        public Task ClearAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task SearchAsync_CancelledCaller_ReturnsWithinHundredMillisecondsAndDoesNotQueueNewSearch()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = new PausedEngine();
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton<ISearchEngine>(engine));
        string path = await fixture.WriteTextAsync("tides.txt", Source, token);
        Guid id = (await fixture.Documents.OpenOrIndexAsync(path, new(), null, token)).Document!.DocumentId;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var previous = fixture.Search.SearchAsync(id, Query, cancellation.Token);
        await engine.Entered.Task.WaitAsync(token);
        try
        {
            long start = Stopwatch.GetTimestamp();
            cancellation.Cancel();
            var cancelled = await previous.WaitAsync(TimeSpan.FromMilliseconds(100), token);
            Assert.InRange(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 0, 100);
            Assert.Equal(SearchStatus.Cancelled, cancelled.Status);
            Assert.Null(cancelled.Response);

            var latest = await fixture.Search.SearchAsync(id, new SearchQuery("latest synthetic query"), token)
                .WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.Equal(SearchStatus.Succeeded, latest.Status);
            Assert.False(engine.Release.Task.IsCompleted);
            Assert.Equal("latest synthetic query",
                Assert.Single(await fixture.Services.GetRequiredService<IQueryHistory>().ListAsync(token)).Query);
        }
        finally
        {
            engine.Release.TrySetResult();
            await engine.Exited.Task.WaitAsync(token);
        }
    }

    private sealed class FailingEngine(Exception failure) : ISearchEngine
    {
        public Task<SearchResponse> SearchAsync(Guid documentId, SearchQuery query, CancellationToken cancellationToken) =>
            Task.FromException<SearchResponse>(failure);
    }

    private sealed class PausedEngine : ISearchEngine
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SearchResponse> SearchAsync(Guid documentId, SearchQuery query, CancellationToken cancellationToken)
        {
            if (query == Query)
            {
                Entered.SetResult();
                await Release.Task;
                Exited.SetResult();
                cancellationToken.ThrowIfCancellationRequested();
            }

            return new SearchResponse([], true, new SearchDiagnostics(default, default, default, default, default));
        }
    }
}
