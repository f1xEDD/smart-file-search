using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartFileSearch.Application;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Cli;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.History;
using SmartFileSearch.Core.Search;
using SmartFileSearch.IntegrationTests.ApplicationServices;
using SmartFileSearch.Search.Indexing;
using Xunit;

using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;
using RawProgress = SmartFileSearch.Core.Documents.IndexingProgress;

namespace SmartFileSearch.IntegrationTests.EdgeCases;

public sealed class RecoveryAndSearchTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitializeAsync_OverwrittenDatabase_RestoresPublishedDocumentsAndSettingsWithEmptyHistory(
        bool hasUnreadableMainIndex)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        const string firstTerm = "calibration";
        const string secondTerm = "obsidian";
        var expectedSettings = new AppSettings(Theme: AppTheme.Dark, MaxResults: 7);
        using var original = fixture.CreateRestartedProvider();
        var first = await IndexAsync(original, await fixture.WriteTextAsync("one.txt", "A calibration report.", token), token);
        var second = await IndexAsync(original, await fixture.WriteTextAsync("two.txt", "An obsidian specimen.", token), token);
        var indexes = original.GetRequiredService<LuceneDocumentIndex>();
        var firstCommit = await indexes.ReadPublishedCommitAsync(first.DocumentId, token);
        var secondCommit = await indexes.ReadPublishedCommitAsync(second.DocumentId, token);
        await original.GetRequiredService<ISettingsStore>().SaveAsync(expectedSettings, token);
        var priorQuery = new QueryHistoryItem("prior synthetic query", SearchMode.Exact, second.DocumentId,
            DateTimeOffset.UnixEpoch);
        var originalHistory = original.GetRequiredService<IQueryHistory>();
        await originalHistory.AddAsync(priorQuery, token);
        Assert.Equal(priorQuery, Assert.Single(await originalHistory.ListAsync(token)));
        Assert.Empty(Directory.EnumerateFiles(fixture.Paths.DataDirectory, "app.db.history*"));
        original.Dispose();

        string restoredPath = fixture.Paths.GetIndexDirectory(second.DocumentId);
        Directory.Move(restoredPath, restoredPath + ".previous");
        if (hasUnreadableMainIndex)
        {
            Directory.CreateDirectory(restoredPath);
            await File.WriteAllTextAsync(Path.Combine(restoredPath, "generation"), Guid.NewGuid().ToString("N"), token);
        }
        Directory.CreateDirectory(restoredPath + ".building");
        string damagedIndex = fixture.Paths.GetIndexDirectory(Guid.NewGuid());
        Directory.CreateDirectory(damagedIndex);
        await File.WriteAllTextAsync(Path.Combine(damagedIndex, "generation"), Guid.NewGuid().ToString("N"), token);
        const string garbage = "synthetic data replacing app.db";
        await File.WriteAllTextAsync(fixture.Paths.DatabasePath, garbage, token);

        using var restarted = fixture.CreateRestartedProvider(services =>
            services.RemoveAll<IDocumentExtractor>().AddSingleton<IDocumentExtractor, UnexpectedExtractor>());
        await restarted.GetRequiredService<IAppInitializer>().InitializeAsync(token);
        var documents = restarted.GetRequiredService<IDocumentService>();
        var history = restarted.GetRequiredService<IQueryHistory>();
        Assert.Empty(await history.ListAsync(token));
        var listing = await documents.ListAsync(token);
        Assert.Equal(2, listing.Length);
        var search = restarted.GetRequiredService<ISearchService>();
        foreach (var (expected, query) in new[] { (firstCommit, firstTerm), (secondCommit, secondTerm) })
        {
            var entry = Assert.Single(listing, item => item.Document.DocumentId == expected.DocumentId);
            Assert.True(entry.SourceExists);
            Assert.Equal(expected, entry.Document);
            Assert.Equal(IndexState.Ready, entry.Document.IndexState);
            var match = await search.SearchAsync(expected.DocumentId, new SearchQuery(query, SearchMode.Exact), token);
            Assert.Equal(SearchStatus.Succeeded, match.Status);
            Assert.Single(match.Response!.Results);
            var reopened = await documents.OpenOrIndexAsync(expected.FilePath, new(), null, token);
            Assert.Equal(IndexingStatus.Reused, reopened.Status);
            Assert.Equal(entry.Document, reopened.Document);
        }

        string archive = Assert.Single(Directory.EnumerateFiles(fixture.Paths.DataDirectory, "app.db.corrupt-*"));
        Assert.Equal(garbage, await File.ReadAllTextAsync(archive, token));
        Assert.True(Directory.Exists(restoredPath));
        Assert.False(Directory.Exists(restoredPath + ".previous"));
        Assert.False(Directory.Exists(restoredPath + ".building"));
        Assert.False(Directory.Exists(damagedIndex));
        Assert.Equal(expectedSettings, await restarted.GetRequiredService<ISettingsStore>().LoadAsync(token));
        Assert.Equal([secondTerm, firstTerm], (await history.ListAsync(token)).Select(item => item.Query));
        Assert.Empty(Directory.EnumerateFiles(fixture.Paths.DataDirectory, "app.db.history*"));
    }

    [Fact]
    public async Task SearchAsync_DeletedSource_FindsIndexedTextAndListReportsMissingSource()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string source = await fixture.WriteTextAsync("deleted.txt", "Calibration instructions for synthetic devices.", token);
        var indexed = await fixture.Indexing.IndexAsync(source, new(), null, token);
        var document = Assert.IsType<DocumentRecord>(indexed.Document);
        Assert.True(Assert.Single(await fixture.Documents.ListAsync(token)).SourceExists);
        File.Delete(source);

        using var restarted = fixture.CreateRestartedProvider();
        var item = Assert.Single(await restarted.GetRequiredService<IDocumentService>().ListAsync(token));
        var outcome = await restarted.GetRequiredService<ISearchService>().SearchAsync(document.DocumentId,
            new SearchQuery("calibration", SearchMode.Exact), token);

        Assert.Equal(document, item.Document);
        Assert.False(item.SourceExists);
        Assert.Equal(SearchStatus.Succeeded, outcome.Status);
        Assert.Single(outcome.Response!.Results);
    }

    [Fact]
    public async Task SearchAsync_InvalidDictionaryEntry_ReportsEntryAndKeepsValidRelations()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string source = await fixture.WriteTextAsync("source.txt", "Calibration is required before operation.", token);
        Directory.CreateDirectory(fixture.Paths.UserDictionariesDirectory);
        await File.WriteAllTextAsync(Path.Combine(fixture.Paths.UserDictionariesDirectory, "custom.json"), """
            {
              "schemaVersion": 1,
              "relations": [
                { "from": "zirconium", "to": ["calibration"], "type": "synonym" },
                { "from": "tungsten", "to": ["calibration"], "type": "invalid" }
              ]
            }
            """, token);

        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        int exitCode = await SfsCli.RunAsync(["search", source, "zirconium", "--data-dir", fixture.Paths.DataDirectory,
            "--fail-on-empty"], output, error, token);

        Assert.Equal(0, exitCode);
        Assert.Contains("Calibration", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("custom.json", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("tungsten", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("InvalidType", error.ToString(), StringComparison.Ordinal);

        int invalidRelation = await SfsCli.RunAsync(["search", source, "tungsten", "--data-dir", fixture.Paths.DataDirectory,
            "--fail-on-empty"], TextWriter.Null, TextWriter.Null, token);
        Assert.Equal(3, invalidRelation);
    }

    [Theory]
    [InlineData("", SearchMode.Exact, QueryNoticeCode.EmptyQuery, 0)]
    [InlineData("", SearchMode.Smart, QueryNoticeCode.EmptyQuery, 0)]
    [InlineData("как", SearchMode.Exact, QueryNoticeCode.StopWordsOnly, 0)]
    [InlineData("как", SearchMode.Smart, QueryNoticeCode.StopWordsOnly, 1)]
    [Trait("AC", "AC-23")]
    public async Task SearchAsync_EmptyOrStopWords_ReturnsModeSpecificNoticeAndResults(string text, SearchMode mode,
        QueryNoticeCode noticeCode, int resultCount)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string path = await fixture.WriteTextAsync("source.txt", "как оформить возврат", token);
        var document = await IndexAsync(fixture.Services, path, token);

        var outcome = await fixture.Search.SearchAsync(document.DocumentId, new SearchQuery(text, mode), token);

        Assert.Equal(SearchStatus.Succeeded, outcome.Status);
        var response = Assert.IsType<SearchResponse>(outcome.Response);
        Assert.Equal(noticeCode, Assert.Single(response.Notices).Code);
        Assert.Equal(resultCount, response.Results.Length);
    }

    [Fact]
    public async Task SearchAsync_MoreThan64Concepts_TruncatesAndReportsLimit()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string terms = string.Join(' ', Enumerable.Range(0, 64).Select(number =>
            FormattableString.Invariant($"term{(char)('a' + number / 26)}{(char)('a' + number % 26)}")));
        var document = await IndexAsync(fixture.Services, await fixture.WriteTextAsync("source.txt", terms, token), token);

        var outcome = await fixture.Search.SearchAsync(document.DocumentId,
            new SearchQuery(terms + " absent", SearchMode.Exact), token);

        Assert.Equal(SearchStatus.Succeeded, outcome.Status);
        var response = Assert.IsType<SearchResponse>(outcome.Response);
        Assert.Single(response.Results);
        var notice = Assert.Single(response.Notices);
        Assert.Equal(QueryNoticeCode.Truncated, notice.Code);
        Assert.Equal("64", Assert.Single(notice.Args));
    }

    private static async Task<DocumentRecord> IndexAsync(IServiceProvider services, string path, CancellationToken cancellationToken)
    {
        var outcome = await services.GetRequiredService<IIndexingService>().IndexAsync(path, new(), null, cancellationToken);
        Assert.Equal(IndexingStatus.Indexed, outcome.Status);
        return Assert.IsType<DocumentRecord>(outcome.Document);
    }

    private sealed class UnexpectedExtractor : IDocumentExtractor
    {
        public FileFormat Format => FileFormat.Txt;
        public bool CanHandle(string path, ReadOnlySpan<byte> header) => true;

        public Task<ExtractedDocument> ExtractAsync(string path, IProgress<RawProgress>? progress,
            CancellationToken cancellationToken) => throw new InvalidOperationException("Recovery must not extract source text.");
    }
}
