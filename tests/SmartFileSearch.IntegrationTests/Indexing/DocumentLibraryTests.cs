using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Search;
using SmartFileSearch.DocumentProcessing.FormatDetection;
using SmartFileSearch.Infrastructure.Storage;
using SmartFileSearch.Search.Indexing;
using Xunit;

using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.IntegrationTests.Indexing;

public sealed class DocumentLibraryTests
{
    [Fact]
    [Trait("AC", "AC-03")]
    [Trait("AC", "AC-11")]
    public async Task FindCandidatesAsync_ReopenedLibraryAndMissingSource_UsesPersistedIndex()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("payments completed", token);
        var ready = await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "payments completed"), token);
        fixture.Index.Dispose();
        File.Move(fixture.SourcePath, fixture.SourcePath + ".renamed");

        using var registry = new SqliteDocumentRegistry(fixture.Paths);
        using var index = new LuceneDocumentIndex(fixture.Paths.IndexesDirectory);
        var library = new DocumentLibrary(registry, new DocumentFormatDetector(), fixture.Versions, index);

        (await library.GetAsync(record.DocumentId, token)).Should().Be(ready);
        var result = await index.FindCandidatesAsync(record.DocumentId, IndexTestLibrary.Query("payment"), SearchMode.Smart, 1, token);
        result.Candidates.Should().ContainSingle().Which.Fragment.Text.Should().Be("payments completed");
    }

    [Fact]
    [Trait("AC", "AC-19")]
    public async Task OpenAsync_UnchangedTouchedAndMovedFile_ReusesIndexAndReportsHashOnlyWhenNeeded()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("payment", token);
        var ready = await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "payment"), token);
        var reports = new List<IndexingProgress>();
        var progress = new InlineProgress<IndexingProgress>(reports.Add);
        var formatDetector = new CountingDetector();
        var library = new DocumentLibrary(fixture.Registry, formatDetector, fixture.Versions, fixture.Index);

        using (File.Open(fixture.SourcePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var same = await library.OpenAsync(Path.Combine(fixture.Paths.DataDirectory, ".", "source.txt"), progress, token);
            same.Should().Be(ready);
            reports.Should().BeEmpty();
        }

        File.SetLastWriteTimeUtc(fixture.SourcePath, ready.LastWriteUtc.UtcDateTime.AddHours(-1));
        var touched = await library.OpenAsync(fixture.SourcePath, progress, token);
        touched.Should().Be(ready with { LastWriteUtc = File.GetLastWriteTimeUtc(fixture.SourcePath) });
        reports.Should().ContainSingle().Which.Should().Be(new IndexingProgress(IndexingStage.Hashing, 7, 7));

        string movedPath = Path.Combine(fixture.Paths.DataDirectory, "renamed.txt");
        File.Move(fixture.SourcePath, movedPath);
        var moved = await library.OpenAsync(movedPath, progress, token);
        moved.Should().Be(touched with { FilePath = movedPath, FileName = "renamed.txt" });
        (await library.ListAsync(token)).Should().ContainSingle().Which.Should().Be(moved);
        formatDetector.Calls.Should().Be(0);
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task IndexAsync_TxtRenamedToMarkdown_RebuildsWithNativeStructure()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        const string source = "# Lens calibration\n\nCerulean prism";
        await fixture.OpenTextAsync(source, token);
        using var library = new LocalSearchLibrary(fixture.Paths.DataDirectory);
        var text = await library.Indexer.IndexAsync(fixture.SourcePath, false, null, token);
        text.Document.Format.Should().Be(FileFormat.Txt);

        string markdownPath = Path.ChangeExtension(fixture.SourcePath, ".md");
        File.Move(fixture.SourcePath, markdownPath);
        var markdown = await library.Indexer.IndexAsync(markdownPath, false, null, token);
        markdown.Reused.Should().BeFalse();
        markdown.Document.DocumentId.Should().Be(text.Document.DocumentId);
        markdown.Document.Format.Should().Be(FileFormat.Markdown);
        var hits = await library.Search.SearchAsync(markdown.Document.DocumentId,
            new SearchQuery("cerulean prism", SearchMode.Exact), token);
        var hit = hits.Results.Should().ContainSingle().Which;
        hit.SectionPath.Headings.Should().Equal("Lens calibration");
        hit.Text.Should().Be("Lens calibration\nCerulean prism");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenAsync_ChangedIndexVersion_MarksAndPersistsStale(bool changeAnalyzer)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("payment", token);
        var ready = await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "payment"), token);
        var versions = new FixtureVersions(ready.IndexSchemaVersion + (changeAnalyzer ? 0 : 1),
            ready.AnalyzerVersion + (changeAnalyzer ? 1 : 0));
        var library = new DocumentLibrary(fixture.Registry, new DocumentFormatDetector(), versions, fixture.Index);

        (await library.OpenAsync(fixture.SourcePath, null, token)).Should().Be(ready with { IndexState = IndexState.Stale });
        (await fixture.Registry.GetAsync(record.DocumentId, token))!.IndexState.Should().Be(IndexState.Stale);
    }

    [Fact]
    [Trait("AC", "AC-27")]
    public async Task RecoverInterruptedBuildsAsync_AbandonedBuildAndOrphan_RestoresPriorIndexAndReconcilesRegistry()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("payment", token);
        var ready = await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "payment"), token);
        await fixture.Library.UpdateAsync(ready with { IndexState = IndexState.Building }, token);
        string finalPath = fixture.Paths.GetIndexDirectory(record.DocumentId);
        Directory.Move(finalPath, finalPath + ".previous");
        Directory.CreateDirectory(fixture.StagePath(record.DocumentId));
        var orphan = Guid.NewGuid();
        Directory.CreateDirectory(fixture.StagePath(orphan));
        Directory.CreateDirectory(fixture.Paths.GetIndexDirectory(orphan));

        await fixture.Library.RecoverInterruptedBuildsAsync(token);

        (await fixture.Library.GetAsync(record.DocumentId, token))!.IndexState.Should().Be(IndexState.Failed);
        (await fixture.Index.GetFragmentAsync(record.DocumentId, 0, token))!.Text.Should().Be("payment");
        Directory.Exists(fixture.StagePath(record.DocumentId)).Should().BeFalse();
        Directory.Exists(finalPath + ".previous").Should().BeFalse();
        Directory.Exists(fixture.StagePath(orphan)).Should().BeFalse();
        Directory.Exists(fixture.Paths.GetIndexDirectory(orphan)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetAsync_MissingOrCorruptedIndex_PersistsStale(bool removeDirectory)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("payment", token);
        await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "payment"), token);
        string path = fixture.Paths.GetIndexDirectory(record.DocumentId);
        if (removeDirectory)
        {
            Directory.Delete(path, recursive: true);
        }
        else
        {
            await File.WriteAllTextAsync(Path.Combine(path, "segments_1"), "corrupt", token);
        }

        Func<Task> read = () => fixture.Index.GetFragmentAsync(record.DocumentId, 0, token);
        (await read.Should().ThrowAsync<DocumentProcessingException>()).Which.Code.Should().Be(DocumentErrorCode.CorruptedIndex);
        (await fixture.Library.GetAsync(record.DocumentId, token))!.IndexState.Should().Be(IndexState.Stale);
        (await fixture.Registry.GetAsync(record.DocumentId, token))!.IndexState.Should().Be(IndexState.Stale);
    }

    [Fact]
    public async Task OpenAsync_CorruptedDatabase_ArchivesDatabaseAndFindsPublishedIndexByHash()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("payment", token);
        await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "payment"), token);
        string finalPath = fixture.Paths.GetIndexDirectory(record.DocumentId);
        Directory.Move(finalPath, finalPath + ".previous");
        Directory.CreateDirectory(fixture.StagePath(record.DocumentId));
        const string broken = "invalid SQLite contents";
        await File.WriteAllTextAsync(fixture.Paths.DatabasePath, broken, token);
        string movedPath = Path.Combine(fixture.Paths.DataDirectory, "moved.txt");
        File.Move(fixture.SourcePath, movedPath);
        using var registry = new SqliteDocumentRegistry(fixture.Paths);
        var library = new DocumentLibrary(registry, new DocumentFormatDetector(), fixture.Versions, fixture.Index);

        await library.RecoverInterruptedBuildsAsync(token);
        var reopened = await library.OpenAsync(movedPath, null, token);

        reopened.DocumentId.Should().Be(record.DocumentId);
        reopened.IndexState.Should().Be(IndexState.Ready);
        reopened.FilePath.Should().Be(movedPath);
        var archive = Directory.GetFiles(fixture.Paths.DataDirectory, "app.db.corrupt-*").Should().ContainSingle().Subject;
        (await File.ReadAllTextAsync(archive, token)).Should().Be(broken);
        (await fixture.Index.GetFragmentAsync(record.DocumentId, 0, token))!.Text.Should().Be("payment");
        await using var connection = new SqliteConnection($"Data Source={fixture.Paths.DatabasePath};Pooling=False");
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        (await command.ExecuteScalarAsync(token)).Should().Be(1L);
        command.CommandText = "PRAGMA journal_mode;";
        (await command.ExecuteScalarAsync(token)).Should().Be("wal");
    }

    [Fact]
    [Trait("AC", "AC-15")]
    public async Task DeleteAsync_CachedReader_RemovesIndexAndRegistryRow()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("payment", token);
        await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "payment"), token);
        (await fixture.Index.GetFragmentAsync(record.DocumentId, 0, token)).Should().NotBeNull();

        await fixture.Library.DeleteAsync(record.DocumentId, token);

        (await fixture.Library.GetAsync(record.DocumentId, token)).Should().BeNull();
        Directory.Exists(fixture.Paths.GetIndexDirectory(record.DocumentId)).Should().BeFalse();
        File.Exists(fixture.SourcePath).Should().BeTrue();
    }

    [Fact]
    public async Task OpenAsync_ConcurrentFirstOpens_ShareOneRecordAndPreserveSqlCharacters()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        string path = Path.Combine(fixture.Paths.DataDirectory, "source's text.txt");
        await File.WriteAllTextAsync(path, "document", token);
        using var registry = new SqliteDocumentRegistry(fixture.Paths);
        var other = new DocumentLibrary(registry, new DocumentFormatDetector(), fixture.Versions, fixture.Index);

        var opened = await Task.WhenAll(fixture.Library.OpenAsync(path, null, token), other.OpenAsync(path, null, token));

        opened[0].Should().Be(opened[1]);
        opened[0].IndexState.Should().Be(IndexState.None);
        opened[0].Format.Should().Be(FileFormat.Txt);
        opened[0].FilePath.Should().Be(path);
        (await fixture.Library.ListAsync(token)).Should().ContainSingle();
    }

    private sealed record FixtureVersions(int IndexSchemaVersion, int AnalyzerVersion) : IIndexVersionProvider;

    private sealed class CountingDetector : IDocumentFormatDetector
    {
        public int Calls { get; private set; }

        public FileFormat? Detect(string path, ReadOnlySpan<byte> header)
        {
            Calls++;
            return new DocumentFormatDetector().Detect(path, header);
        }
    }
}
