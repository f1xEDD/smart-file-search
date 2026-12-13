using System.Globalization;
using System.Runtime.CompilerServices;
using Lucene.Net.Store;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Cli;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Infrastructure.Storage;
using SmartFileSearch.IntegrationTests.ApplicationServices;
using SmartFileSearch.IntegrationTests.Indexing;
using SmartFileSearch.Search.Indexing;
using Xunit;

using Progress = SmartFileSearch.Application.Indexing.IndexingProgress;
using RawProgress = SmartFileSearch.Core.Documents.IndexingProgress;
using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;
using Directory = System.IO.Directory;

namespace SmartFileSearch.IntegrationTests.EdgeCases;

public sealed class IndexFailureTests
{
    private const long RequiredBytes = 32 * 1024 * 1024;
    private const string Text = "Calibration confirms the precision of the instrument.";

    [Fact]
    public async Task IndexAsync_TooLittleFreeSpace_FailsBeforeExtractionOrIndexCreation()
    {
        var token = TestContext.Current.CancellationToken;
        var volume = new FixedVolumeSpace(RequiredBytes - 1);
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton<IIndexVolumeSpace>(volume));
        string source = await fixture.WriteTextAsync("input.txt", Text, token);
        var progress = new List<Progress>();

        var outcome = await fixture.Indexing.IndexAsync(source, new(), new InlineProgress<Progress>(progress.Add), token);

        await DocumentInputTests.AssertFailedWithoutIndexAsync(fixture, outcome, DocumentErrorCode.InsufficientDiskSpace, token);
        Assert.Equal(RequiredBytes, outcome.RequiredBytes);
        Assert.Equal(fixture.Paths.IndexesDirectory, volume.CheckedDirectory);
        Assert.False(Directory.Exists(fixture.Paths.IndexesDirectory));
        Assert.DoesNotContain(progress, value => value.Stage == IndexingStage.Extracting);

        volume.AvailableBytes = RequiredBytes;
        Assert.Equal(IndexingStatus.Indexed, (await fixture.Indexing.IndexAsync(source, new(), null, token)).Status);
    }

    [Theory]
    [InlineData(false, unchecked((int)0x80070070))]
    [InlineData(true, unchecked((int)0x80070027))]
    [InlineData(true, unchecked((int)0x80070718))]
    [InlineData(true, 28)]
    public async Task IndexAsync_DiskFullDuringLuceneCommit_CleansStagingAndPreservesReady(bool hasPrevious, int hresult)
    {
        var token = TestContext.Current.CancellationToken;
        hresult = OperatingSystem.IsWindows() && hresult == 28 ? unchecked((int)0x80070070) : hresult;
        var commit = new CommitFailure(hresult);
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton(provider =>
            new LuceneDocumentIndex(provider.GetRequiredService<StoragePaths>().IndexesDirectory)
            {
                OpenWriteDirectory = path => new FailingCommitDirectory(path, commit)
            }));
        string source = await fixture.WriteTextAsync("input.txt", Text, token);
        DocumentRecord? previous = hasPrevious
            ? (await fixture.Indexing.IndexAsync(source, new(), null, token)).Document
            : null;
        string? generation = previous is null ? null : Path.Combine(
            fixture.Paths.GetIndexDirectory(previous.DocumentId), "generation");
        string? published = generation is null ? null : await File.ReadAllTextAsync(generation, token);
        commit.ShouldFail = true;

        var outcome = await fixture.Indexing.IndexAsync(source, new(Force: true), null, token);

        Assert.True(commit.Failed);
        Assert.Equal(IndexingStatus.Failed, outcome.Status);
        Assert.Equal(DocumentErrorCode.InsufficientDiskSpace, outcome.ErrorCode);
        Assert.Equal(RequiredBytes, outcome.RequiredBytes);
        var document = Assert.IsType<DocumentRecord>(outcome.Document);
        Assert.False(Directory.Exists(fixture.Paths.GetIndexDirectory(document.DocumentId) + ".building"));
        if (previous is null)
        {
            await DocumentInputTests.AssertFailedWithoutIndexAsync(fixture, outcome, DocumentErrorCode.InsufficientDiskSpace, token);
        }
        else
        {
            Assert.Equal(previous, document);
            Assert.Equal(previous, await fixture.Documents.GetAsync(previous.DocumentId, token));
            Assert.Equal(published, await File.ReadAllTextAsync(generation!, token));
            var search = await fixture.Search.SearchAsync(previous.DocumentId, new SearchQuery("calibration"), token);
            Assert.Single(search.Response!.Results);
        }
    }

    [Theory]
    [InlineData("en-US", "Required: 32 MiB.")]
    [InlineData("ru-RU", "Требуется 32 МиБ.")]
    public async Task RunAsync_DiskSpaceFailure_LocalizesRequiredMebibytes(string culture, string message)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string path = await fixture.WriteTextAsync("source.txt", Text, token);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            int code = await SfsCli.RunAsync(["index", path, "--data-dir", fixture.Paths.DataDirectory], output, error,
                new FixedVolumeSpace(0), token);
            Assert.Equal(2, code);
            Assert.Empty(output.ToString());
            Assert.Contains(message, error.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndexAsync_SourceRewrittenDuringExtraction_ReportsChangedAndMarksStale(bool streaming)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary(services =>
            services.RemoveAll<IDocumentExtractor>().AddSingleton<IDocumentExtractor>(
                new FailingExtractor(streaming, RewriteSourceAsync, new EndOfStreamException())));
        string path = await fixture.WriteTextAsync("source.txt", Text, token);

        var outcome = await fixture.Indexing.IndexAsync(path, new(), null, token);

        Assert.Equal(IndexingStatus.Failed, outcome.Status);
        Assert.Equal(DocumentErrorCode.FileChangedDuringIndexing, outcome.ErrorCode);
        var record = Assert.IsType<DocumentRecord>(outcome.Document);
        Assert.Equal(IndexState.Stale, record.IndexState);
        Assert.Equal(record, await fixture.Documents.GetAsync(record.DocumentId, token));
        var search = await fixture.Search.SearchAsync(record.DocumentId, new SearchQuery("calibration"), token);
        Assert.Equal(Application.Searching.SearchStatus.IndexNotReady, search.Status);
        Assert.False(Directory.Exists(fixture.Paths.GetIndexDirectory(record.DocumentId)));
        Assert.False(Directory.Exists(fixture.Paths.GetIndexDirectory(record.DocumentId) + ".building"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IndexAsync_SourceMissingOrUnreadableDuringExtraction_ReportsSourceUnavailable(bool deleteSource)
    {
        var token = TestContext.Current.CancellationToken;
        var extractor = deleteSource
            ? new FailingExtractor(true, DeleteSourceAsync, new EndOfStreamException())
            : new FailingExtractor(true, RewriteSourceAsync, new IOException("Synthetic read failure."));
        using var fixture = new ApplicationTestLibrary(services =>
            services.RemoveAll<IDocumentExtractor>().AddSingleton<IDocumentExtractor>(extractor));
        string path = await fixture.WriteTextAsync("source.txt", Text, token);

        var outcome = await fixture.Indexing.IndexAsync(path, new(), null, token);

        Assert.Equal(IndexingStatus.Failed, outcome.Status);
        Assert.Equal(DocumentErrorCode.SourceUnavailable, outcome.ErrorCode);
        var record = Assert.IsType<DocumentRecord>(outcome.Document);
        Assert.Equal(IndexState.None, record.IndexState);
        Assert.Equal(record, await fixture.Documents.GetAsync(record.DocumentId, token));
        string indexPath = fixture.Paths.GetIndexDirectory(record.DocumentId);
        Assert.False(Directory.Exists(indexPath));
        Assert.False(Directory.Exists(indexPath + ".building"));
    }

    [Fact]
    public async Task IndexAsync_UnknownFreeSpace_ContinuesIndexing()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary(services =>
            services.AddSingleton<IIndexVolumeSpace>(new FixedVolumeSpace(null)));
        string path = await fixture.WriteTextAsync("source.txt", Text, token);

        var outcome = await fixture.Indexing.IndexAsync(path, new(), null, token);

        Assert.Equal(IndexingStatus.Indexed, outcome.Status);
    }

    [Theory]
    [InlineData(500L * 1024 * 1024, false)]
    [InlineData(500L * 1024 * 1024 + 1, true)]
    public async Task IndexAsync_SourceLargerThan500MiB_WarnsBeforeHashingOrExtraction(long simulatedLength, bool warns)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton(provider =>
            new DocumentIndexingService(provider.GetRequiredService<DocumentLibrary>(),
                provider.GetRequiredService<SqliteDocumentRegistry>(), provider.GetRequiredService<IIndexVersionProvider>(),
                provider.GetRequiredService<IDocumentIndexWriter>(), provider.GetServices<IDocumentExtractor>(),
                provider.GetRequiredService<IFragmenter>(), provider.GetRequiredService<StoragePaths>(),
                provider.GetRequiredService<IIndexVolumeSpace>()) { ReadSourceLength = _ => simulatedLength }));
        string path = await fixture.WriteTextAsync("source.txt", Text, token);
        var updates = new List<Progress>();

        var inspection = await fixture.Documents.InspectAsync(path, token);
        Assert.Null(inspection.ErrorCode);
        Assert.Equal(simulatedLength, inspection.SizeBytes);
        Assert.Equal(warns, inspection.IsLarge);
        Assert.Equal(2 * simulatedLength, inspection.EstimatedIndexBytes);
        Assert.Empty(await fixture.Documents.ListAsync(token));

        var outcome = await fixture.Indexing.IndexAsync(path, new(), new InlineProgress<Progress>(updates.Add), token);

        Assert.Equal(IndexingStatus.Indexed, outcome.Status);
        Assert.Equal(IndexingStage.Hashing, updates[0].Stage);
        Assert.Equal(0, updates[0].Fraction);
        Assert.Contains(updates, update => update.Stage == IndexingStage.Extracting);
        if (warns)
        {
            Assert.Contains(FormattableString.Invariant($"{simulatedLength} bytes"), updates[0].Message, StringComparison.Ordinal);
            Assert.DoesNotContain(updates.Skip(1), update => update.Message == updates[0].Message);
        }
        else
        {
            Assert.Null(updates[0].Message);
        }
    }

    private static Task RewriteSourceAsync(string path, CancellationToken cancellationToken) =>
        File.WriteAllTextAsync(path, Text + " The source was rewritten.", cancellationToken);

    private static Task DeleteSourceAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        File.Delete(path);
        return Task.CompletedTask;
    }

    private sealed class FixedVolumeSpace(long? availableBytes) : IIndexVolumeSpace
    {
        public long? AvailableBytes { get; set; } = availableBytes;
        public string? CheckedDirectory { get; private set; }

        public long? GetAvailableBytes(string indexesDirectory)
        {
            CheckedDirectory = indexesDirectory;
            return AvailableBytes;
        }
    }

    private sealed class CommitFailure(int hresult)
    {
        public int HResult { get; } = hresult;
        public bool ShouldFail { get; set; }
        public bool Failed { get; set; }
    }

    private sealed class FailingCommitDirectory(DirectoryInfo path, CommitFailure failure) : SimpleFSDirectory(path)
    {
        public override IndexOutput CreateOutput(string name, IOContext context)
        {
            if (failure.ShouldFail && !failure.Failed && name.StartsWith("segments_", StringComparison.Ordinal))
            {
                failure.Failed = true;
                throw new IOException("Synthetic write failure.", failure.HResult);
            }
            return base.CreateOutput(name, context);
        }
    }

    private sealed class FailingExtractor(bool streaming, Func<string, CancellationToken, Task> editSource, Exception error)
        : IDocumentExtractor
    {
        public FileFormat Format => FileFormat.Txt;
        public bool CanHandle(string path, ReadOnlySpan<byte> header) => true;

        public Task<ExtractedDocument> ExtractAsync(string path, IProgress<RawProgress>? progress,
            CancellationToken cancellationToken) => streaming
                ? Task.FromResult(new ExtractedDocument(new DocumentMetadata(), token => ReadBlocksAsync(path, token)))
                : EditAndFailAsync<ExtractedDocument>(path, cancellationToken);

        private async IAsyncEnumerable<Block> ReadBlocksAsync(string path,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return await EditAndFailAsync<Block>(path, cancellationToken);
        }

        private async Task<T> EditAndFailAsync<T>(string path, CancellationToken cancellationToken)
        {
            await editSource(path, cancellationToken);
            throw new DocumentProcessingException(DocumentErrorCode.CorruptedDocument, "Synthetic malformed source.", error);
        }
    }
}
