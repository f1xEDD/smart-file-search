using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Lucene.Net.Util;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartFileSearch.Application;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using SmartFileSearch.DocumentProcessing.Text;
using SmartFileSearch.IntegrationTests.Indexing;
using SmartFileSearch.IntegrationTests.Pdf;
using SmartFileSearch.Infrastructure.Storage;
using SmartFileSearch.Search.Indexing;
using SmartFileSearch.TestFixtures;
using UglyToad.PdfPig.Content;
using Xunit;

using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;
using Progress = SmartFileSearch.Application.Indexing.IndexingProgress;
using RawProgress = SmartFileSearch.Core.Documents.IndexingProgress;

namespace SmartFileSearch.IntegrationTests.ApplicationServices;

[Collection(PdfStreamingMemoryTestsDefinition.Name)]
public sealed class IndexingServiceTests
{
    private const string SyntheticText = "The copper spectrometer records calibration measurements.";
    private static readonly SearchQuery Query = new("\"copper spectrometer\"", SearchMode.Exact);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-15")]
    public async Task IndexAsync_LargePdfCancelledAtTenPercent_CleansStageAndPreservesPreviousReady(bool previousReady)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        using var pdf = CreateLargePdf();
        DocumentRecord? original = null;
        SearchOutcome? before = null;
        if (previousReady)
        {
            original = (await fixture.Documents.OpenOrIndexAsync(pdf.Path, new(), null, token)).Document!;
            Assert.Equal(IndexState.Ready, original.IndexState);
            before = await fixture.Search.SearchAsync(original.DocumentId, Query, token);
            Assert.NotEmpty(before.Response!.Results);
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reports = new List<(Progress Progress, long Timestamp)>();
        long cancelledAt = 0;
        var progress = new InlineProgress<Progress>(value =>
        {
            reports.Add((value, Stopwatch.GetTimestamp()));
            if (value.Fraction >= 0.10 && cancelledAt == 0)
            {
                cancelledAt = Stopwatch.GetTimestamp();
                cancellation.Cancel();
            }
        });
        var outcome = await fixture.Indexing.IndexAsync(pdf.Path, new(Force: previousReady), progress, cancellation.Token);

        Assert.NotEqual(0, cancelledAt);
        Assert.InRange(Stopwatch.GetElapsedTime(cancelledAt).TotalMilliseconds, 0, 2000);
        Assert.Equal(IndexingStatus.Cancelled, outcome.Status);
        AssertNoStaging(fixture);
        Assert.Equal(outcome.Document, await fixture.Documents.GetAsync(outcome.Document!.DocumentId, token));
        Assert.InRange(reports[^1].Progress.Fraction, 0.10, 1);
        for (int i = 1; i < reports.Count; i++)
        {
            Assert.InRange(reports[i].Progress.Fraction, reports[i - 1].Progress.Fraction, 1);
            Assert.True(reports[i].Progress.Stage >= reports[i - 1].Progress.Stage);
        }

        // Stage transitions and completion are delivered immediately. Bound the periodic reports within a stage.
        var periodic = reports.Take(reports.Count - 1).Where((report, i) => i > 0 &&
            report.Progress.Stage == reports[i - 1].Progress.Stage).ToArray();
        Assert.All(periodic, report => Assert.InRange(periodic.Count(other => other.Timestamp >= report.Timestamp &&
            Stopwatch.GetElapsedTime(report.Timestamp, other.Timestamp) < TimeSpan.FromSeconds(1)), 1, 11));

        if (original is not null)
        {
            Assert.Equal(original, outcome.Document);
            var after = await fixture.Search.SearchAsync(original.DocumentId, Query, token);
            Assert.Equal(SearchStatus.Succeeded, after.Status);
            Assert.Equal(JsonSerializer.Serialize(before!.Response!.Results), JsonSerializer.Serialize(after.Response!.Results));
        }
        else
        {
            Assert.Equal(IndexState.Cancelled, outcome.Document.IndexState);
            Assert.False(Directory.Exists(fixture.Paths.GetIndexDirectory(outcome.Document.DocumentId)));
        }
    }

    [Fact]
    [Trait("AC", "AC-15")]
    public async Task IndexAsync_ChangedSourceCancelledAtCommitCheckpoint_RestoresCurrentStaleRecord()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string path = await fixture.WriteTextAsync("source.txt", SyntheticText, token);
        var original = (await fixture.Indexing.IndexAsync(path, new(), null, token)).Document!;
        await File.AppendAllTextAsync(path, " Revised calibration procedure.", token);
        var source = new FileInfo(path);
        string hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, token)));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);

        var progress = new InlineProgress<Progress>(value =>
        {
            if (value.Stage == IndexingStage.Committing)
            {
                cancellation.Cancel();
            }
        });
        var outcome = await fixture.Indexing.IndexAsync(path, new(), progress, cancellation.Token);

        Assert.Equal(IndexingStatus.Cancelled, outcome.Status);
        Assert.Equal(original with
        {
            IndexState = IndexState.Stale, ContentSha256 = hash, SizeBytes = source.Length, LastWriteUtc = source.LastWriteTimeUtc
        }, outcome.Document);
        var after = await fixture.Search.SearchAsync(original.DocumentId, Query, token);
        Assert.Equal(SearchStatus.IndexNotReady, after.Status);
        Assert.Equal(outcome.Document, after.Document);
        Assert.Null(after.Response);
        AssertNoStaging(fixture);
    }

    [Fact]
    [Trait("AC", "AC-15")]
    public async Task IndexAsync_CancelledInsideLuceneCommit_ReturnsWithinTwoSecondsAndCleansStaging()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var commit = new CommitProbe(cancellation);
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton(provider =>
            new LuceneDocumentIndex(provider.GetRequiredService<StoragePaths>().IndexesDirectory) { WriterInfoStream = commit }));
        string path = await fixture.WriteTextAsync("commit.txt", SyntheticText, token);

        var outcome = await fixture.Indexing.IndexAsync(path, new(), null, cancellation.Token)
            .WaitAsync(TimeSpan.FromSeconds(10), token);

        Assert.NotEqual(0, commit.CancelledAt);
        Assert.InRange(Stopwatch.GetElapsedTime(commit.CancelledAt).TotalMilliseconds, 0, 2000);
        Assert.Equal(IndexingStatus.Cancelled, outcome.Status);
        Assert.Equal(IndexState.Cancelled, outcome.Document?.IndexState);
        AssertNoStaging(fixture);
    }

    [Theory]
    [InlineData(IndexingStage.Hashing)]
    [InlineData(IndexingStage.Committing)]
    [Trait("AC", "AC-15")]
    public async Task IndexAsync_CancelledAtHashingOrCommitCheckpoint_StopsAndLeavesNoStaging(IndexingStage stage)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string source = await fixture.WriteTextAsync("sample.txt", SyntheticText, token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new IndexingRequest
        {
            RawProgress = new InlineProgress<RawProgress>(progress =>
            {
                if (progress.Stage == stage && entered.TrySetResult())
                {
                    // Hold the real writer or hash stream at its cancellation checkpoint.
                    cancellation.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
                }
            })
        };
        var run = fixture.Indexing.IndexAsync(source, request, null, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        if (stage == IndexingStage.Committing)
        {
            Assert.Single(Directory.EnumerateDirectories(fixture.Paths.IndexesDirectory, "*.building"));
        }
        var stopwatch = Stopwatch.StartNew();
        cancellation.Cancel();
        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(2), token);

        Assert.InRange(stopwatch.Elapsed.TotalMilliseconds, 0, 2000);
        Assert.Equal(IndexingStatus.Cancelled, outcome.Status);
        Assert.Equal(IndexState.Cancelled, outcome.Document?.IndexState);
        AssertNoStaging(fixture);
        var retry = await fixture.Indexing.IndexAsync(source, new(), null, token);
        Assert.Equal(IndexingStatus.Indexed, retry.Status);
        Assert.Equal(outcome.Document!.DocumentId, retry.Document!.DocumentId);
        Assert.Equal(64, retry.Document.ContentSha256.Length);
    }

    [Fact]
    [Trait("AC", "AC-14")]
    public async Task IndexAsync_SingleThreadedContext_SearchOnAnotherDocumentCanFinishDuringBuild()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        using var pdf = CreateLargePdf();
        var existing = await fixture.Indexing.IndexAsync(
            await fixture.WriteTextAsync("other.txt", SyntheticText, token), new(), null, token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var extracting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pump = new TaskCompletionSource<(Task<IndexingOutcome> Run, TimeSpan CallTime, bool AlreadyComplete)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new IndexingRequest
        {
            RawProgress = new InlineProgress<RawProgress>(progress =>
            {
                if (progress.Stage == IndexingStage.Extracting && extracting.TrySetResult())
                {
                    cancellation.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
                }
            })
        };
        var thread = new Thread(() =>
        {
            var context = new SingleThreadContext();
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                var stopwatch = Stopwatch.StartNew();
                Task<IndexingOutcome> run = fixture.Indexing.IndexAsync(pdf.Path, request, null, cancellation.Token);
                var elapsed = stopwatch.Elapsed;
                context.Post(_ => pump.SetResult((run, elapsed, run.IsCompleted)), null);
                context.RunNext();
            }
            catch (Exception exception)
            {
                pump.TrySetException(exception);
            }
        }) { IsBackground = true };
        thread.Start();

        var call = await pump.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        try
        {
            Assert.False(call.AlreadyComplete);
            Assert.InRange(call.CallTime.TotalMilliseconds, 0, 50);
            await extracting.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var other = await fixture.Search.SearchAsync(existing.Document!.DocumentId, Query, token)
                .WaitAsync(TimeSpan.FromSeconds(3), token);
            Assert.Equal(SearchStatus.Succeeded, other.Status);
            Assert.NotEmpty(other.Response!.Results);
            Assert.False(call.Run.IsCompleted);
        }
        finally
        {
            await cancellation.CancelAsync();
            await call.Run.WaitAsync(TimeSpan.FromSeconds(2), token);
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("joiner")]
    [InlineData("starter")]
    public async Task IndexAsync_ConcurrentCalls_ShareExtractionAndOnlyStarterCancelsBuild(string cancel)
    {
        var token = TestContext.Current.CancellationToken;
        var extractor = new CountingExtractor(paused: true);
        using var fixture = WithExtractor(extractor);
        string source = await fixture.WriteTextAsync("first.txt", SyntheticText, token);
        using var starter = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var joiner = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reports = new List<Progress>();
        var first = fixture.Indexing.IndexAsync(source, new(), null, starter.Token);
        await extractor.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        var second = fixture.Indexing.IndexAsync(source, new(Force: true), new InlineProgress<Progress>(reports.Add), joiner.Token);
        var current = Assert.Single(reports);
        Assert.Equal(IndexingStage.Extracting, current.Stage);
        Assert.Equal(0.08, current.Fraction);

        if (cancel == "joiner")
        {
            joiner.Cancel();
            Assert.Equal(IndexingStatus.Cancelled, (await second.WaitAsync(TimeSpan.FromSeconds(2), token)).Status);
            Assert.False(first.IsCompleted);
        }

        if (cancel == "starter")
        {
            starter.Cancel();
            var outcome = await first.WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.Equal(IndexingStatus.Cancelled, outcome.Status);
            Assert.Same(outcome, await second.WaitAsync(TimeSpan.FromSeconds(2), token));
            Assert.NotEmpty(reports);
        }
        else
        {
            extractor.Release.TrySetResult();
            var outcome = await first.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(IndexingStatus.Indexed, outcome.Status);
            if (cancel == "none")
            {
                Assert.Same(outcome, await second.WaitAsync(TimeSpan.FromSeconds(2), token));
                Assert.Equal(1, reports[^1].Fraction);
            }
        }

        Assert.Equal(1, extractor.Calls);
        AssertNoStaging(fixture);
    }

    [Fact]
    public async Task IndexAsync_ForceJoinsReuse_StartsOneReplacement()
    {
        var token = TestContext.Current.CancellationToken;
        var extractor = new CountingExtractor(paused: false);
        using var fixture = WithExtractor(extractor);
        string path = await fixture.WriteTextAsync("ready.txt", SyntheticText, token);
        var first = await fixture.Indexing.IndexAsync(path, new(), null, token);
        Assert.Equal(IndexingStatus.Indexed, first.Status);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var progress = new InlineProgress<Progress>(_ =>
        {
            if (entered.TrySetResult())
            {
                release.Wait(TimeSpan.FromSeconds(10), token);
            }
        });
        var reuse = fixture.Indexing.IndexAsync(path, new(), progress, token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var force = fixture.Indexing.IndexAsync(path, new(Force: true), null, token);
            Assert.False(force.IsCompleted);
            release.Set();

            Assert.Equal(IndexingStatus.Reused, (await reuse).Status);
            var replacement = await force;
            Assert.Equal(IndexingStatus.Indexed, replacement.Status);
            Assert.Equal(first.Document!.DocumentId, replacement.Document!.DocumentId);
            Assert.Equal(2, extractor.Calls);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task DeleteAsync_InProcessBuild_CancelsAndWaitsBeforeDeleting()
    {
        var token = TestContext.Current.CancellationToken;
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var extractor = new CountingExtractor(paused: false) { ReplaceBlocks = PausedBlocks };
        using var fixture = WithExtractor(extractor);
        string path = await fixture.WriteTextAsync("delete.txt", SyntheticText, token);
        var opened = await fixture.Services.GetRequiredService<IDocumentLibrary>().OpenAsync(path, null, token);
        var build = fixture.Indexing.IndexAsync(path, new(), null, token);
        try
        {
            await staged.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var deletion = fixture.Documents.DeleteAsync(opened.DocumentId, token);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.False(deletion.IsCompleted);
            release.SetResult();
            await deletion.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(IndexingStatus.Cancelled, (await build).Status);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.True(File.Exists(path));
        Assert.Null(await fixture.Documents.GetAsync(opened.DocumentId, token));
        Assert.False(Directory.Exists(fixture.Paths.GetIndexDirectory(opened.DocumentId)));
        AssertNoStaging(fixture);

        async IAsyncEnumerable<Block> PausedBlocks(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken buildToken)
        {
            using var registration = buildToken.Register(() => cancelled.TrySetResult());
            staged.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            buildToken.ThrowIfCancellationRequested();
            yield break;
        }
    }

    [Fact]
    public async Task DeleteAsync_BuildStillHashingKnownPath_CancelsBeforeRemovingRecord()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string path = await fixture.WriteTextAsync("hashing.txt", SyntheticText, token);
        var original = (await fixture.Indexing.IndexAsync(path, new(), null, token)).Document!;
        await File.AppendAllTextAsync(path, " Revised text.", token);
        var hashing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var request = new IndexingRequest
        {
            RawProgress = new InlineProgress<RawProgress>(progress =>
            {
                if (progress.Stage == IndexingStage.Hashing && hashing.TrySetResult())
                {
                    release.Wait(TimeSpan.FromSeconds(10), token);
                }
            })
        };
        var build = fixture.Indexing.IndexAsync(path, request, null, token);
        try
        {
            await hashing.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var deletion = fixture.Services.GetRequiredService<IDocumentLibrary>().DeleteAsync(original.DocumentId, token);
            Assert.False(deletion.IsCompleted);
            release.Set();

            Assert.Equal(IndexingStatus.Cancelled, (await build.WaitAsync(TimeSpan.FromSeconds(5), token)).Status);
            await deletion.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        finally
        {
            release.Set();
        }

        Assert.True(File.Exists(path));
        Assert.Empty(await fixture.Documents.ListAsync(token));
        Assert.False(Directory.Exists(fixture.Paths.GetIndexDirectory(original.DocumentId)));
        AssertNoStaging(fixture);
    }

    [Fact]
    public async Task IndexAsync_DifferentDocuments_CanBuildWhileFirstExtractorIsPaused()
    {
        var token = TestContext.Current.CancellationToken;
        var paused = new CountingExtractor(paused: true);
        using var fixture = new ApplicationTestLibrary(services =>
        {
            services.RemoveAll<IDocumentExtractor>();
            services.AddSingleton<IDocumentExtractor>(paused);
            services.AddSingleton<IDocumentExtractor, SmartFileSearch.DocumentProcessing.Markdown.MarkdownDocumentExtractor>();
        });
        string firstPath = await fixture.WriteTextAsync("first.txt", SyntheticText, token);
        string secondPath = await fixture.WriteTextAsync("second.md", SyntheticText, token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var first = fixture.Indexing.IndexAsync(firstPath, new(), null, cancellation.Token);
        await paused.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        try
        {
            var second = await fixture.Indexing.IndexAsync(secondPath, new(), null, token)
                .WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(IndexingStatus.Indexed, second.Status);
            Assert.False(first.IsCompleted);
        }
        finally
        {
            await cancellation.CancelAsync();
            Assert.Equal(IndexingStatus.Cancelled, (await first).Status);
        }
    }

    [Fact]
    [Trait("AC", "AC-19")]
    public async Task OpenOrIndexAsync_UnchangedThenMoved_ReusesDigestAndDoesNotExtractAgain()
    {
        var token = TestContext.Current.CancellationToken;
        var extractor = new CountingExtractor(paused: false);
        using var fixture = WithExtractor(extractor);
        string source = await fixture.WriteTextAsync("first.txt", SyntheticText, token);
        var first = await fixture.Documents.OpenOrIndexAsync(source, new(), null, token);
        Assert.Equal(IndexingStatus.Indexed, first.Status);

        var reused = await fixture.Documents.OpenOrIndexAsync(source, new(), null, token);
        string moved = Path.Combine(fixture.Paths.DataDirectory, "moved.txt");
        File.Move(source, moved);
        var movedResult = await fixture.Documents.OpenOrIndexAsync(moved, new(), null, token);

        Assert.Equal(IndexingStatus.Reused, reused.Status);
        Assert.Equal(first.Document, reused.Document);
        Assert.Equal(IndexingStatus.Reused, movedResult.Status);
        Assert.Equal(first.Document! with { FilePath = moved, FileName = "moved.txt" }, movedResult.Document);
        Assert.Equal(1, extractor.Calls);
    }

    [Fact]
    [Trait("AC", "AC-27")]
    public async Task InitializeAsync_InterruptedBuilds_MarksFailedAndRemovesStagingIdempotently()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string source = await fixture.WriteTextAsync("interrupted.txt", SyntheticText, token);
        var library = fixture.Services.GetRequiredService<IDocumentLibrary>();
        var document = await library.OpenAsync(source, null, token);
        await library.UpdateAsync(document with { IndexState = IndexState.Building }, token);
        Directory.CreateDirectory(fixture.Paths.GetIndexDirectory(document.DocumentId) + ".building");

        var initializer = fixture.Services.GetRequiredService<IAppInitializer>();
        await Task.WhenAll(initializer.InitializeAsync(token), initializer.InitializeAsync(token));
        await initializer.InitializeAsync(token);
        AssertNoStaging(fixture);
        Assert.Equal(IndexState.Failed, (await fixture.Documents.GetAsync(document.DocumentId, token))!.IndexState);
        Assert.Equal(IndexingStatus.Indexed, (await fixture.Documents.OpenOrIndexAsync(source, new(), null, token)).Status);
    }

    [Theory]
    [InlineData("broken.pdf", DocumentErrorCode.CorruptedDocument, true)]
    [InlineData("broken.docx", DocumentErrorCode.CorruptedDocument, true)]
    [InlineData("unknown.exe", DocumentErrorCode.UnsupportedFormat, false)]
    public async Task IndexAsync_BadSource_ReturnsDocumentError(string name, DocumentErrorCode error, bool registered)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string path = await fixture.WriteTextAsync(name, "invalid document bytes", token);

        var outcome = await fixture.Indexing.IndexAsync(path, new(), null, token);

        Assert.Equal(IndexingStatus.Failed, outcome.Status);
        Assert.Equal(error, outcome.ErrorCode);
        Assert.Equal(registered ? IndexState.Failed : null, outcome.Document?.IndexState);
        if (outcome.Document is { } record)
        {
            Assert.Equal(record, await fixture.Documents.GetAsync(record.DocumentId, token));
            Assert.False(Directory.Exists(fixture.Paths.GetIndexDirectory(record.DocumentId)));
        }
        AssertNoStaging(fixture);
    }

    [Fact]
    [Trait("AC", "AC-19")]
    public async Task IndexAsync_UnchangedSourceOpenForWriting_ReusesIndexWithoutExtraction()
    {
        var token = TestContext.Current.CancellationToken;
        var extractor = new CountingExtractor(paused: false);
        using var fixture = WithExtractor(extractor);
        string path = await fixture.WriteTextAsync("source.txt", SyntheticText, token);
        var indexed = await fixture.Indexing.IndexAsync(path, new(), null, token);
        Assert.Equal(IndexingStatus.Indexed, indexed.Status);
        using var writer = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);

        var reused = await fixture.Indexing.IndexAsync(path, new(), null, token);

        Assert.Equal(IndexingStatus.Reused, reused.Status);
        Assert.Equal(indexed.Document, reused.Document);
        Assert.Equal(1, extractor.Calls);
    }

    [Fact]
    public async Task IndexAsync_ChangedSourceOpenForWriting_IndexesUpdatedContent()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string path = await fixture.WriteTextAsync("source.txt", SyntheticText, token);
        var indexed = await fixture.Indexing.IndexAsync(path, new(), null, token);
        Assert.Equal(IndexingStatus.Indexed, indexed.Status);
        using var writer = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        writer.Seek(0, SeekOrigin.End);
        await writer.WriteAsync(" New zirconium readings."u8.ToArray(), token);
        await writer.FlushAsync(token);

        var updated = await fixture.Indexing.IndexAsync(path, new(), null, token);

        Assert.Equal(IndexingStatus.Indexed, updated.Status);
        Assert.Equal(indexed.Document!.DocumentId, updated.Document!.DocumentId);
        Assert.Equal(writer.Length, updated.Document.SizeBytes);
        Assert.NotEqual(indexed.Document.ContentSha256, updated.Document.ContentSha256);
        var search = await fixture.Search.SearchAsync(updated.Document.DocumentId, new("zirconium", SearchMode.Exact), token);
        Assert.Equal(SearchStatus.Succeeded, search.Status);
        Assert.NotEmpty(search.Response!.Results);
    }

    [Fact]
    public async Task IndexAsync_ExclusiveSourceLock_ReturnsSourceUnavailableAndKeepsReadyRecord()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string path = await fixture.WriteTextAsync("source.txt", SyntheticText, token);
        var ready = (await fixture.Indexing.IndexAsync(path, new(), null, token)).Document!;
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        bool lockIsEffective;
        try
        {
            using var probe = File.OpenRead(path);
            lockIsEffective = false;
        }
        catch (IOException)
        {
            lockIsEffective = true;
        }
        Assert.SkipUnless(lockIsEffective, "The filesystem allows reading through FileShare.None.");

        var reused = await fixture.Indexing.IndexAsync(path, new(), null, token);
        Assert.Equal(IndexingStatus.Reused, reused.Status);
        Assert.Equal(ready, reused.Document);

        var outcome = await fixture.Indexing.IndexAsync(path, new(Force: true), null, token);

        Assert.Equal(IndexingStatus.Failed, outcome.Status);
        Assert.Equal(DocumentErrorCode.SourceUnavailable, outcome.ErrorCode);
        Assert.Equal(ready, outcome.Document);
        Assert.Equal(ready, await fixture.Documents.GetAsync(ready.DocumentId, token));
        AssertNoStaging(fixture);
    }

    [Fact]
    public async Task IndexAsync_StreamingExtraction_ReportsStagesInOrder()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string path = await fixture.WriteTextAsync("source.txt", SyntheticText + "\n\nAnother synthetic paragraph.", token);
        var reports = new List<Progress>();
        var stagesWhileReading = new List<IndexingStage>();
        var request = new IndexingRequest
        {
            RawProgress = new InlineProgress<RawProgress>(value =>
            {
                if (value.Stage == IndexingStage.Fragmenting)
                {
                    stagesWhileReading.Add(reports[^1].Stage);
                }
            })
        };

        var outcome = await fixture.Indexing.IndexAsync(path, request, new InlineProgress<Progress>(reports.Add), token);

        Assert.Equal(IndexingStatus.Indexed, outcome.Status);
        Assert.Equal(new[] { IndexingStage.Extracting, IndexingStage.Extracting }, stagesWhileReading);
        Assert.Equal(new[] { IndexingStage.Hashing, IndexingStage.Extracting, IndexingStage.Fragmenting,
            IndexingStage.Indexing, IndexingStage.Committing }, reports.Select(report => report.Stage).Distinct());
        Assert.Equal(1, reports[^1].Fraction);
    }

    [Fact]
    public async Task IndexAsync_MissingSource_ReturnsSourceUnavailableWithoutRegistration()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string path = Path.Combine(fixture.Paths.DataDirectory, "missing.txt");

        var outcome = await fixture.Indexing.IndexAsync(path, new(), null, token);

        Assert.Equal(IndexingStatus.Failed, outcome.Status);
        Assert.Equal(DocumentErrorCode.SourceUnavailable, outcome.ErrorCode);
        Assert.Null(outcome.Document);
        Assert.Empty(await fixture.Documents.ListAsync(token));
    }

    [Fact]
    [Trait("AC", "AC-15")]
    public async Task IndexAsync_CancelledAfterPublication_ReturnsIndexedAndKeepsPublishedRecord()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton(provider =>
            new LuceneDocumentIndex(provider.GetRequiredService<StoragePaths>().IndexesDirectory)
            {
                MoveDirectory = (source, destination) =>
                {
                    Directory.Move(source, destination);
                    if (source.EndsWith(".building", StringComparison.Ordinal))
                    {
                        cancellation.Cancel();
                    }
                }
            }));
        string path = await fixture.WriteTextAsync("publication.txt", SyntheticText, token);

        var outcome = await fixture.Indexing.IndexAsync(path, new(), null, cancellation.Token);

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(IndexingStatus.Indexed, outcome.Status);
        Assert.Equal(IndexState.Ready, outcome.Document?.IndexState);
        Assert.Equal(outcome.Document, await fixture.Documents.GetAsync(outcome.Document!.DocumentId, token));
        AssertNoStaging(fixture);
    }

    [Fact]
    public async Task IndexAsync_LazyExtractionReadFails_ReturnsSourceUnavailableAndRestoresPreviousState()
    {
        var token = TestContext.Current.CancellationToken;
        var extractor = new CountingExtractor(paused: false)
        {
            ReplaceBlocks = _ => InterruptedBlocks()
        };
        using var fixture = WithExtractor(extractor);
        string path = await fixture.WriteTextAsync("intact.txt", SyntheticText, token);

        var outcome = await fixture.Indexing.IndexAsync(path, new(), null, token);

        Assert.Equal(IndexingStatus.Failed, outcome.Status);
        Assert.Equal(DocumentErrorCode.SourceUnavailable, outcome.ErrorCode);
        Assert.Equal(IndexState.None, outcome.Document?.IndexState);
        Assert.Equal(outcome.Document, await fixture.Documents.GetAsync(outcome.Document!.DocumentId, token));
        AssertNoStaging(fixture);

        static async IAsyncEnumerable<Block> InterruptedBlocks()
        {
            yield return await Task.FromException<Block>(new IOException("Synthetic source read failed."));
        }
    }

    [Fact]
    public async Task IndexAsync_LucenePublicationFails_ReturnsStorageErrorAndKeepsPreviousIndexSearchable()
    {
        var token = TestContext.Current.CancellationToken;
        bool failPublication = false;
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton(provider =>
            new LuceneDocumentIndex(provider.GetRequiredService<StoragePaths>().IndexesDirectory)
            {
                MoveDirectory = (source, destination) =>
                {
                    if (failPublication && source.EndsWith(".building", StringComparison.Ordinal))
                    {
                        throw new UnauthorizedAccessException("Synthetic publication failure.");
                    }
                    Directory.Move(source, destination);
                }
            }));
        string path = await fixture.WriteTextAsync("ready.txt", SyntheticText, token);
        var original = (await fixture.Indexing.IndexAsync(path, new(), null, token)).Document!;
        var before = await fixture.Search.SearchAsync(original.DocumentId, Query, token);
        failPublication = true;

        var outcome = await fixture.Indexing.IndexAsync(path, new(Force: true), null, token);

        Assert.Equal(IndexingStatus.Failed, outcome.Status);
        Assert.Equal(DocumentErrorCode.IndexStorageFailed, outcome.ErrorCode);
        Assert.Equal(original, outcome.Document);
        var after = await fixture.Search.SearchAsync(original.DocumentId, Query, token);
        Assert.Equal(SearchStatus.Succeeded, after.Status);
        Assert.NotEmpty(after.Response!.Results);
        Assert.Equal(JsonSerializer.Serialize(before.Response!.Results), JsonSerializer.Serialize(after.Response.Results));
        AssertNoStaging(fixture);
    }

    private static ApplicationTestLibrary WithExtractor(CountingExtractor extractor) => new(services =>
    {
        services.RemoveAll<IDocumentExtractor>();
        services.AddSingleton<IDocumentExtractor>(extractor);
    });

    private static PdfFixture CreateLargePdf()
    {
        var pdf = new PdfFixture();
        pdf.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            for (int pageNumber = 1; pageNumber <= 1500; pageNumber++)
            {
                var page = builder.AddPage(PageSize.A4);
                PdfFixture.AddLine(page, font, FormattableString.Invariant($"Entry {pageNumber}: {SyntheticText}"), 600);
            }
        });
        return pdf;
    }

    private static void AssertNoStaging(ApplicationTestLibrary fixture) =>
        Assert.False(Directory.Exists(fixture.Paths.IndexesDirectory) &&
            Directory.EnumerateDirectories(fixture.Paths.IndexesDirectory, "*.building").Any());

    private sealed class SingleThreadContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _callbacks = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_callbacks)
            {
                _callbacks.Enqueue((d, state));
            }
        }

        public void RunNext()
        {
            (SendOrPostCallback Callback, object? State) next;
            lock (_callbacks)
            {
                next = _callbacks.Dequeue();
            }
            next.Callback(next.State);
        }
    }

    private sealed class CountingExtractor(bool paused) : IDocumentExtractor
    {
        private readonly TxtDocumentExtractor _inner = new();
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<CancellationToken, IAsyncEnumerable<Block>>? ReplaceBlocks { get; init; }
        public FileFormat Format => _inner.Format;

        public bool CanHandle(string path, ReadOnlySpan<byte> header) => _inner.CanHandle(path, header);

        public async Task<ExtractedDocument> ExtractAsync(string path, IProgress<RawProgress>? progress,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Entered.TrySetResult();
            if (paused)
            {
                await Release.Task.WaitAsync(cancellationToken);
            }

            if (ReplaceBlocks is { } readBlocks)
            {
                return new ExtractedDocument(new DocumentMetadata(), readBlocks);
            }

            return await _inner.ExtractAsync(path, progress, cancellationToken);
        }
    }

    private sealed class CommitProbe(CancellationTokenSource cancellation) : InfoStream
    {
        public long CancelledAt { get; private set; }

        public override bool IsEnabled(string component) => component == "IW";

        public override void Message(string component, string message)
        {
            // Lucene emits this from its commit path before preparing the segments.
            if (CancelledAt == 0 && message == "commit: now prepare")
            {
                CancelledAt = Stopwatch.GetTimestamp();
                cancellation.Cancel();
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2215",
            Justification = "InfoStream.Dispose(bool) is abstract and the probe owns no resources.")]
        protected override void Dispose(bool disposing) { }
    }
}
