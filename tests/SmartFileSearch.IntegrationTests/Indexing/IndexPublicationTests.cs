using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using AwesomeAssertions;
using Lucene.Net.Index;
using Lucene.Net.Store;
using Directory = System.IO.Directory;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Search.Analysis;
using SmartFileSearch.Search.Indexing;
using Xunit;

namespace SmartFileSearch.IntegrationTests.Indexing;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class IndexReaderCacheTestsDefinition
{
    public const string Name = "Index reader cache";
}

[Collection(IndexReaderCacheTestsDefinition.Name)]
public sealed class IndexPublicationTests(ITestOutputHelper output)
{
    [Fact]
    public async Task WithSnapshotAsync_BatchedAndConcurrentDocFreq_ReturnsConsistentCounts()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("payment", token);
        await fixture.Index.BuildAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "payment"), null, token);
        var term = new Term(SearchFields.Exact, "payment");
        const int batchSize = 1000;
        const int concurrentReads = 200;
        int CountBatch(LuceneDocumentIndex.IndexSnapshot snapshot)
        {
            int total = 0;
            for (int i = 0; i < batchSize; i++)
            {
                total += snapshot.Reader.DocFreq(term);
            }

            return total;
        }

        (await fixture.Index.WithSnapshotAsync(record.DocumentId, CountBatch, token)).Should().Be(batchSize);
        var sequentialSamples = new TimeSpan[5];
        for (int run = 0; run < sequentialSamples.Length; run++)
        {
            long started = Stopwatch.GetTimestamp();
            int batched = await fixture.Index.WithSnapshotAsync(record.DocumentId, CountBatch, token);
            sequentialSamples[run] = Stopwatch.GetElapsedTime(started);
            batched.Should().Be(batchSize);
        }

        Array.Sort(sequentialSamples);
        TimeSpan sequentialMedian = sequentialSamples[sequentialSamples.Length / 2];

        var locks = new NativeFSLockFactory(Path.Combine(fixture.Paths.IndexesDirectory, ".locks"));
        using var publicationLock = locks.MakeLock($"{record.DocumentId:D}.publish.lock");
        publicationLock.Obtain().Should().BeTrue();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = Enumerable.Range(0, concurrentReads).Select(async _ =>
        {
            await start.Task.WaitAsync(timeout.Token);
            return await fixture.Index.GetDocFreqAsync(record.DocumentId, term, timeout.Token);
        }).ToArray();
        var stopwatch = Stopwatch.StartNew();
        start.SetResult();
        var counts = await Task.WhenAll(reads);
        TimeSpan parallelTime = stopwatch.Elapsed;

        counts.Should().OnlyContain(count => count == 1);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"docFreq warm snapshot, {batchSize} sequential: {sequentialMedian.TotalMilliseconds:F3} ms median " +
            $"(range {sequentialSamples[0].TotalMilliseconds:F3}–{sequentialSamples[^1].TotalMilliseconds:F3} ms); " +
            $"{concurrentReads} concurrent requests with publication lock held: {parallelTime.TotalMilliseconds:F3} ms."));
    }

    [Fact]
    public async Task ListAsync_ReadyDocuments_LeavesReaderCacheUntouchedAndEvictsLeastRecentlyUsed()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        const int cacheSize = LuceneDocumentIndex.ReaderCacheCapacity;
        cacheSize.Should().Be(8);
        var documents = new List<DocumentRecord>();
        var readers = new List<DirectoryReader>();
        for (int i = 0; i <= cacheSize; i++)
        {
            var path = Path.Combine(fixture.Paths.DataDirectory, FormattableString.Invariant($"source-{i:D2}.txt"));
            await File.WriteAllTextAsync(path, "payment", token);
            var document = await fixture.Library.OpenAsync(path, null, token);
            documents.Add(await fixture.PublishAsync(document, IndexTestLibrary.Fragments(document.DocumentId, "payment"), token));
            if (i < cacheSize)
            {
                readers.Add(await OpenReaderAsync(document.DocumentId));
            }
        }

        (await fixture.Library.ListAsync(token)).Should().BeEquivalentTo(documents);
        (await OpenReaderAsync(documents[0].DocumentId)).Should().BeSameAs(readers[0]);
        readers[1].RefCount.Should().Be(1);
        await OpenReaderAsync(documents[cacheSize].DocumentId);
        readers[1].RefCount.Should().Be(0);
        readers[0].RefCount.Should().Be(1);
        (await OpenReaderAsync(documents[1].DocumentId)).Should().NotBeSameAs(readers[1]);
        fixture.Index.Dispose();
        readers[0].RefCount.Should().Be(0);

        Task<DirectoryReader> OpenReaderAsync(Guid documentId) =>
            fixture.Index.WithSnapshotAsync(documentId, snapshot => snapshot.Reader, token);
    }

    [Fact]
    [Trait("AC", "AC-26")]
    public async Task BuildAsync_ParallelReadsDuringReplacement_ObserveOnlyCompleteGenerations()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        using var consumer = new LuceneDocumentIndex(fixture.Paths.IndexesDirectory);
        var record = await fixture.OpenTextAsync("stable source", token);
        await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "old", "old"), token);
        (await ReadGenerationAsync()).Should().Be("old old");

        var stagingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<IndexStats> writer = fixture.Index.BuildAsync(record, PausedFragmentsAsync(token), null, token);
        try
        {
            await stagingStarted.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            var before = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(ReadGenerationAsync, token)));
            before.Should().OnlyContain(text => text == "old old");

            var startReads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = Enumerable.Range(0, 16).Select(async _ =>
            {
                await startReads.Task.WaitAsync(token);
                for (int read = 0; read < 16; read++)
                {
                    (await ReadGenerationAsync()).Should().BeOneOf("old old", "new new");
                }
            }).ToArray();
            startReads.SetResult();
            resumeWriter.SetResult();
            await Task.WhenAll(reads.Append(writer));
        }
        finally
        {
            resumeWriter.TrySetResult();
            await writer;
        }

        (await ReadGenerationAsync()).Should().Be("new new");
        Directory.Exists(fixture.StagePath(record.DocumentId)).Should().BeFalse();
        Directory.Exists(fixture.Paths.GetIndexDirectory(record.DocumentId) + ".previous").Should().BeFalse();

        Task<string> ReadGenerationAsync() => consumer.WithSnapshotAsync(record.DocumentId, snapshot =>
        {
            var first = FragmentFields.Decode(record.DocumentId, snapshot.Searcher.Doc(0));
            var second = FragmentFields.Decode(record.DocumentId, snapshot.Searcher.Doc(1));
            return $"{first.Text} {second.Text}";
        }, token);

        async IAsyncEnumerable<Fragment> PausedFragmentsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var fragment in IndexTestLibrary.Fragments(record.DocumentId, "new", "new")
                               .WithCancellation(cancellationToken))
            {
                yield return fragment;
                if (fragment.FragmentId == 0)
                {
                    stagingStarted.SetResult();
                    await resumeWriter.Task.WaitAsync(cancellationToken);
                }
            }
        }
    }

    [Fact]
    [Trait("AC", "AC-15")]
    public async Task BuildAsync_CleanupCannotRemoveOpenStagingFile_PreservesOriginalFailure()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("source", token);
        await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "old"), token);
        var originalFailure = new InvalidOperationException("Indexing interrupted by the fragment stream.");
        string heldPath = Path.Combine(fixture.StagePath(record.DocumentId), "held.tmp");
        FileStream? held = null;
        try
        {
            var progress = new InlineProgress<IndexingProgress>(update =>
            {
                if (update.Stage == IndexingStage.Indexing)
                {
                    held = File.Open(heldPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                    throw originalFailure;
                }
            });
            Func<Task> build = () => fixture.Index.BuildAsync(record,
                IndexTestLibrary.Fragments(record.DocumentId, "new"), progress, token);

            (await build.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(originalFailure);
            if (OperatingSystem.IsWindows())
            {
                File.Exists(heldPath).Should().BeTrue();
            }

            (await fixture.Index.GetFragmentAsync(record.DocumentId, 0, token))!.Text.Should().Be("old");
        }
        finally
        {
            held?.Dispose();
        }

        await fixture.Library.RecoverInterruptedBuildsAsync(token);
        Directory.Exists(fixture.StagePath(record.DocumentId)).Should().BeFalse();
    }

    [Fact]
    public async Task BuildAsync_DiskFullWhileCommitting_ReportsThreeTimesUtf8TextSize()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync(new string('x', 2000), token);
        await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "old"), token);
        const string text = "оплата заказа";
        int requiredBytes = 3 * Encoding.UTF8.GetByteCount(text);
        var diskFull = new IOException("Disk full", OperatingSystem.IsWindows() ? 112 : 28);
        var progress = new InlineProgress<IndexingProgress>(update =>
        {
            if (update.Stage == IndexingStage.Committing)
            {
                throw diskFull;
            }
        });
        Func<Task> build = () => fixture.Index.BuildAsync(record,
            IndexTestLibrary.Fragments(record.DocumentId, text), progress, token);

        var failure = (await build.Should().ThrowAsync<DocumentProcessingException>()).Which;
        failure.Code.Should().Be(DocumentErrorCode.InsufficientDiskSpace);
        failure.RequiredBytes.Should().Be(requiredBytes);
        failure.InnerException.Should().BeSameAs(diskFull);
        failure.Message.Should().Contain(FormattableString.Invariant($"{requiredBytes} bytes"));
        Directory.Exists(fixture.StagePath(record.DocumentId)).Should().BeFalse();
        (await fixture.Index.GetFragmentAsync(record.DocumentId, 0, token))!.Text.Should().Be("old");
    }
}
