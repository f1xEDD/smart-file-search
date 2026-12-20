using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using Xunit;

namespace SmartFileSearch.IntegrationTests.ApplicationServices;

public sealed class FragmentServiceTests
{
    [Fact]
    public async Task GetFragmentAsync_ReadyIndex_ReadsNeighboursEdgesAndMissingFragment()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var document = await IndexAsync(fixture, token);
        File.Delete(document.FilePath);
        int count = document.Stats!.FragmentCount;
        Assert.True(count >= 5);
        var fragments = fixture.Services.GetRequiredService<IFragmentService>();

        var start = await ReadAsync(0);
        Assert.Null(start.PrevId);
        var second = await ReadAsync(Assert.IsType<int>(start.NextId));
        Assert.Equal(start.FragmentId, second.PrevId);
        var third = await ReadAsync(Assert.IsType<int>(second.NextId));
        Assert.Equal(second.FragmentId, third.PrevId);
        Assert.NotEmpty(third.Text);
        Assert.Equal(document.DocumentId, third.DocumentId);
        var end = await ReadAsync(count - 1);
        Assert.Equal(count - 2, end.PrevId);
        Assert.Null(end.NextId);
        Assert.Equal(new(FragmentReadStatus.FragmentNotFound),
            await fragments.GetFragmentAsync(document.DocumentId, count, token));
        Assert.Equal(new(FragmentReadStatus.DocumentNotFound), await fragments.GetFragmentAsync(Guid.NewGuid(), 0, token));

        async Task<Fragment> ReadAsync(int id)
        {
            var outcome = await fragments.GetFragmentAsync(document.DocumentId, id, token);
            Assert.Equal(FragmentReadStatus.Found, outcome.Status);
            return Assert.IsType<Fragment>(outcome.Fragment);
        }
    }

    [Fact]
    public async Task GetFragmentAsync_NonReadyDocument_DoesNotReadIndex()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary(services =>
            services.AddSingleton<IDocumentIndexReader>(new FailingReader(new InvalidOperationException())));
        var document = await IndexAsync(fixture, token);
        await fixture.Services.GetRequiredService<IDocumentLibrary>()
            .UpdateAsync(document with { IndexState = IndexState.Stale }, token);
        var fragments = fixture.Services.GetRequiredService<IFragmentService>();

        Assert.Equal(new(FragmentReadStatus.IndexNotReady), await fragments.GetFragmentAsync(document.DocumentId, 0, token));
    }

    [Fact]
    public async Task GetFragmentAsync_CorruptCommit_ReportsNotReadyAndPersistsStaleLikeSearch()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var document = await IndexAsync(fixture, token);
        string commit = Assert.Single(Directory.EnumerateFiles(fixture.Paths.GetIndexDirectory(document.DocumentId), "segments_*"));
        File.Move(commit, Path.Combine(fixture.Paths.DataDirectory, Path.GetFileName(commit)));
        var fragments = fixture.Services.GetRequiredService<IFragmentService>();

        Assert.Equal(new(FragmentReadStatus.IndexNotReady), await fragments.GetFragmentAsync(document.DocumentId, 0, token));
        Assert.Equal(IndexState.Stale, (await fixture.Documents.GetAsync(document.DocumentId, token))?.IndexState);
        Assert.Equal(SearchStatus.IndexNotReady,
            (await fixture.Search.SearchAsync(document.DocumentId, new("Прилив"), token)).Status);
        Assert.Equal(new(FragmentReadStatus.IndexNotReady), await fragments.GetFragmentAsync(document.DocumentId, 0, token));
    }

    [Fact]
    public async Task GetFragmentAsync_TemporaryFailureAndCancellation_KeepReadyRecord()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary(services =>
            services.AddSingleton<IDocumentIndexReader>(new FailingReader(new IOException("Synthetic read failure."))));
        var document = await IndexAsync(fixture, token);
        var fragments = fixture.Services.GetRequiredService<IFragmentService>();

        Assert.Equal(new(FragmentReadStatus.IndexUnavailable), await fragments.GetFragmentAsync(document.DocumentId, 0, token));
        Assert.Equal(IndexState.Ready, (await fixture.Documents.GetAsync(document.DocumentId, token))?.IndexState);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fragments.GetFragmentAsync(document.DocumentId, 0, new CancellationToken(canceled: true)));
    }

    private static async Task<DocumentRecord> IndexAsync(ApplicationTestLibrary fixture, CancellationToken cancellationToken)
    {
        const string line = "Перед приливом команда проверяет приборы, записывает измерения, сверяет номера и готовит журнал наблюдений.";
        string source = string.Join("\n", Enumerable.Range(1, 200).Select(i => $"{i}. {line}"));
        string path = await fixture.WriteTextAsync("tides.txt", source, cancellationToken);
        var outcome = await fixture.Documents.OpenOrIndexAsync(path, new(), null, cancellationToken);
        return Assert.IsType<DocumentRecord>(outcome.Document);
    }

    private sealed class FailingReader(Exception exception) : IDocumentIndexReader
    {
        public Task<Fragment?> GetFragmentAsync(Guid documentId, int fragmentId, CancellationToken cancellationToken) =>
            Task.FromException<Fragment?>(exception);

        public Task<IndexCandidates> FindCandidatesAsync(Guid documentId, ParsedQuery query, SearchMode mode,
            int maxCandidates, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
