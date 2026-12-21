using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Answers;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Cli;
using SmartFileSearch.Core.Answers;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Search.Indexing;
using Xunit;

namespace SmartFileSearch.IntegrationTests.ApplicationServices;

public sealed class HybridSearchTests
{
    [Theory]
    [Trait("AC", "AC-S7")]
    [InlineData(.5499f, RelevanceTier.Low)]
    [InlineData(.55f, RelevanceTier.Medium)]
    public async Task SearchAsync_IncidentalVocabulary_AppliesQuestionBoundary(float cosine, RelevanceTier expected)
    {
        var token = TestContext.Current.CancellationToken;
        var fake = new Embeddings { QueryVector = [cosine, MathF.Sqrt(1 - cosine * cosine)] };
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton<IEmbeddingGenerator>(fake));
        string path = await fixture.WriteTextAsync("synthetic.txt", "Check the pressure gauge.", token);
        var indexed = await fixture.Indexing.IndexAsync(path, new(), null, token);
        Assert.True((await indexed.SemanticIndex!).Ready);
        var query = new SearchQuery("Pressure gauge calibration schedule?");
        var result = await fixture.Search.SearchAsync(indexed.Document!.DocumentId, query, token);
        var hit = Assert.Single(result.Response!.Results);
        Assert.False(hit.SemanticOnly);
        Assert.Equal(1, hit.Explanation.LexicalRank);
        Assert.Equal(expected, hit.RelevanceTier);
        Assert.Equal(cosine, hit.Explanation.SemanticSimilarity);
    }

    [Fact]
    [Trait("AC", "AC-S4")]
    public async Task BuildSemanticIndexAsync_CancelledCpuBuild_ResumesAtLastCompleteRow()
    {
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var fake = new Embeddings { Backend = AnswerBackend.Cpu };
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton<IEmbeddingGenerator>(fake));
        string path = await fixture.WriteTextAsync("resume.md", "# Alpha\n\nFirst.\n\n# Beta\n\nSecond.", token);
        var indexed = await fixture.Indexing.IndexAsync(path, new() { BuildSemanticIndex = false }, null, token);
        Guid id = indexed.Document!.DocumentId;
        var progress = new CancelAfterFirst(stop);
        Assert.False((await fixture.Documents.BuildSemanticIndexAsync(id, progress, stop.Token))!.Ready);
        Assert.True(progress.Estimated);
        var resumed = await fixture.Documents.BuildSemanticIndexAsync(id, null, token);
        Assert.True(resumed!.Ready);
        Assert.Equal(1, resumed.EmbeddedFragments);
        Assert.Equal(2, fake.EmbeddedFragments);
    }

    private sealed class CancelAfterFirst(CancellationTokenSource stop) : IProgress<IndexingProgress>
    {
        public bool Estimated { get; private set; }

        public void Report(IndexingProgress value)
        {
            if (value.ProcessedUnits != 1) return;
            Estimated = value.EstimatedRemaining.HasValue;
            stop.Cancel();
        }
    }

    [Fact]
    [Trait("AC", "AC-S4")]
    public async Task BuildSemanticIndexAsync_CpuRequiresConsent_BuildsOnlyAfterApproval()
    {
        var token = TestContext.Current.CancellationToken;
        var fake = new Embeddings { Backend = AnswerBackend.Cpu };
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton<IEmbeddingGenerator>(fake));
        string path = await fixture.WriteTextAsync("synthetic.txt", "Rotate the valve.", token);
        var indexed = await fixture.Indexing.IndexAsync(path, new() { BuildSemanticIndex = false }, null, token);
        Guid id = indexed.Document!.DocumentId;
        Assert.True((await fixture.Documents.BuildSemanticIndexAsync(id, null, false, token))!.NeedsCpuApproval);
        Assert.Equal(0, fake.EmbeddedFragments);
        Assert.Equal(0, fake.Warmups);
        Assert.True((await fixture.Documents.BuildSemanticIndexAsync(id, null, true, token))!.Ready);
        Assert.True((await fixture.Documents.BuildSemanticIndexAsync(id, null, false, token))!.Ready);
        Assert.Equal(1, fake.EmbeddedFragments);
        Assert.Equal(0, fake.Warmups);
    }

    [Fact]
    [Trait("AC", "AC-S4")]
    public async Task IndexAsync_CancelDuringInference_ImmediatelyReplacesLexicalIndex()
    {
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var fake = new Embeddings { Pause = true, DelayCancellation = true, Backend = AnswerBackend.Cpu };
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton<IEmbeddingGenerator>(fake));
        string path = await fixture.WriteTextAsync("replace.md", "# First\n\nInitial sample.", token);
        var first = await fixture.Indexing.IndexAsync(path, new(), null, stop.Token);
        await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        try
        {
            await stop.CancelAsync();
            Assert.Single(Directory.GetFiles(fixture.Paths.IndexesDirectory, ".vectors-*.partial"));
            await File.WriteAllTextAsync(path, "# Second\n\nReplacement sample.", token);
            var next = await fixture.Indexing.IndexAsync(path, new(Force: true) { BuildSemanticIndex = false }, null, token);
            Assert.Equal(IndexingStatus.Indexed, next.Status);
            Assert.Equal(first.Document!.DocumentId, next.Document!.DocumentId);
            Assert.False(first.SemanticIndex!.IsCompleted);
        }
        finally { fake.Release.TrySetResult(); }
        Assert.False((await first.SemanticIndex!).Ready);
        Assert.True((await fixture.Documents.BuildSemanticIndexAsync(first.Document!.DocumentId, null, token))!.Ready);
        Assert.Empty(Directory.GetFiles(fixture.Paths.IndexesDirectory, ".vectors-*.partial"));
    }

    [Fact]
    [Trait("AC", "AC-S7")]
    public async Task SearchAsync_QuestionWithoutNeighbors_LowersMediumAndPreservesScore()
    {
        var token = TestContext.Current.CancellationToken;
        var fake = new Embeddings { QueryVector = [0, 1] };
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton<IEmbeddingGenerator>(fake));
        string path = await fixture.WriteTextAsync("synthetic.txt", "Check the pressure gauge.", token);
        var indexed = await fixture.Indexing.IndexAsync(path, new() { BuildSemanticIndex = false }, null, token);
        Guid id = indexed.Document!.DocumentId;
        var query = new SearchQuery("Pressure gauge calibration schedule?");
        var before = Assert.Single((await fixture.Search.SearchAsync(id, query, token)).Response!.Results);
        Assert.True((await fixture.Documents.BuildSemanticIndexAsync(id, null, token))!.Ready);
        var after = Assert.Single((await fixture.Search.SearchAsync(id, query, token)).Response!.Results);
        Assert.Equal(RelevanceTier.Medium, before.RelevanceTier);
        Assert.Equal(RelevanceTier.Low, after.RelevanceTier);
        Assert.Equal(before.Score, after.Score);
        Assert.Null(after.Explanation.SemanticRank);
        Assert.False(after.SemanticOnly);
    }

    [Fact]
    public async Task InitializeAsync_OrphanedSnapshots_RemovesOnlyAppPdfFiles()
    {
        using var fixture = new ApplicationTestLibrary();
        string temp = Directory.CreateDirectory(Path.Combine(fixture.Paths.DataDirectory, "temp")).FullName;
        string orphan = Path.Combine(temp, $"pdf-{Guid.NewGuid():N}.tmp");
        string other = Path.Combine(temp, "pdf-unrelated.tmp");
        File.WriteAllBytes(orphan, []);
        File.WriteAllBytes(other, []);
        await fixture.Services.GetRequiredService<SmartFileSearch.Application.IAppInitializer>()
            .InitializeAsync(TestContext.Current.CancellationToken);
        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(other));
    }

    [Fact]
    [Trait("AC", "AC-S4")]
    public async Task IndexAsync_RepeatedInputsAcrossBatches_EmbedsOnceAndRetainsEveryOrdinal()
    {
        var token = TestContext.Current.CancellationToken;
        var fake = new Embeddings();
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton<IEmbeddingGenerator>(fake));
        string text = string.Concat(Enumerable.Repeat("# Alpha\n\nIdentical text.\n\n", 17)) + "# Beta\n\nIdentical text.";
        string path = await fixture.WriteTextAsync("repeated.md", text, token);
        var outcome = await fixture.Indexing.IndexAsync(path, new(), null, token);
        Assert.True((await outcome.SemanticIndex!.WaitAsync(token)).Ready);
        Assert.Equal(2, fake.EmbeddedFragments);
        var response = await fixture.Search.SearchAsync(outcome.Document!.DocumentId, new("unrelated"), token);
        Assert.Equal(Enumerable.Range(0, 17), response.Response!.Results.Select(hit => Assert.Single(hit.FragmentIds)));
        var other = await fixture.Search.SearchAsync(outcome.Document.DocumentId, new("orthogonal"), token);
        Assert.Equal(17, Assert.Single(Assert.Single(other.Response!.Results).FragmentIds));
    }

    [Fact]
    [Trait("AC", "AC-S1")]
    [Trait("AC", "AC-S2")]
    [Trait("AC", "AC-S3")]
    [Trait("AC", "AC-S4")]
    public async Task IndexAsync_PendingVectorsServesLexicalThenFindsParaphrase()
    {
        var token = TestContext.Current.CancellationToken;
        var fake = new Embeddings { Pause = true };
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton<IEmbeddingGenerator>(fake));
        string path = await fixture.WriteTextAsync("synthetic.txt", "Rotate the valve with code AX-90.", token);
        var updates = new RecordingProgress();
        var outcome = await fixture.Indexing.IndexAsync(path, new(), updates, token);
        var build = Assert.IsAssignableFrom<Task<SemanticIndexOutcome>>(outcome.SemanticIndex);
        using var unblock = token.Register(() => fake.Release.TrySetResult());
        await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        Guid id = outcome.Document!.DocumentId;
        var query = new SearchQuery("Twist the spigot");
        try
        {
            Assert.False(build.IsCompleted);
            Assert.True((await fixture.Search.SearchAsync(id, query, token)).Response!.NoRelevantResults);
            Assert.False((await fixture.Search.SearchAsync(id, new("rotate valve"), token)).Response!.NoRelevantResults);
        }
        finally
        {
            fake.Release.TrySetResult();
        }

        Assert.True((await build.WaitAsync(token)).Ready);
        var hit = Assert.Single((await fixture.Search.SearchAsync(id, query, token)).Response!.Results);
        Assert.Equal(0, Assert.Single(hit.FragmentIds));
        Assert.True(hit.SemanticOnly);
        Assert.Empty(hit.Highlights);
        Assert.Equal(1, hit.Explanation.SemanticSimilarity);
        var output = SearchOutput.Create(id, (await fixture.Search.SearchAsync(id, query, token)).Response!,
            explain: true, russian: false);
        var row = Assert.Single(output.Results);
        Assert.Null(row.LexicalRank);
        Assert.Equal(1, row.SemanticRank);
        Assert.Equal(1f, row.Similarity);
        Assert.Contains("semantic rank 1, cosine 1.00000", output.Format(russian: false), StringComparison.Ordinal);

        var overlap = await fixture.Search.SearchAsync(id, new("rotate valve"), token);
        var merged = Assert.Single(SearchOutput.Create(id, overlap.Response!, explain: true, russian: true).Results);
        Assert.Equal(1, merged.LexicalRank);
        Assert.Equal(1, merged.SemanticRank);
        Assert.Equal(1f, merged.Similarity);
        Assert.False(merged.SemanticOnly);
        Assert.Contains(updates.Values, value => value.IsSemantic && value.Fraction == 1);
        Assert.True((await fixture.Search.SearchAsync(id, query with { Mode = SearchMode.Exact }, token)).Response!.NoRelevantResults);
        Assert.False(Assert.Single((await fixture.Search.SearchAsync(id, new("AX-90"), token)).Response!.Results).SemanticOnly);

        fake.Status = ModelStatus.Missing;
        Assert.True((await fixture.Search.SearchAsync(id, query, token)).Response!.NoRelevantResults);
    }

    [Fact]
    [Trait("AC", "AC-S4")]
    public async Task IndexAsync_CancelledThenModelChanged_RebuildsAndDeleteRemovesFile()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var fake = new Embeddings { Pause = true };
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton<IEmbeddingGenerator>(fake));
        string source = await fixture.WriteTextAsync("synthetic.txt", "Rotate the valve once.", token);
        var first = await fixture.Indexing.IndexAsync(source, new(), null, cancellation.Token);
        Guid id = first.Document!.DocumentId;
        string vectors = fixture.Services.GetRequiredService<LuceneDocumentIndex>().GetVectorPath(id);
        await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        await cancellation.CancelAsync();
        Assert.False((await first.SemanticIndex!.WaitAsync(token)).Ready);
        Assert.False(File.Exists(vectors));
        Assert.Equal(IndexingStatus.Reused, (await fixture.Indexing.IndexAsync(source,
            new() { BuildSemanticIndex = false }, null, token)).Status);

        fake.Pause = false;
        var indexed = await fixture.Documents.BuildSemanticIndexAsync(id, null, token);
        Assert.True(indexed!.Ready);
        Assert.True(File.Exists(vectors));
        byte[] previous = await File.ReadAllBytesAsync(vectors, token);
        fake.ModelId = "second-model";
        Assert.True((await fixture.Search.SearchAsync(id, new("Twist the spigot"), token)).Response!.NoRelevantResults);
        var rebuilt = await fixture.Documents.BuildSemanticIndexAsync(id, null, token);
        Assert.True(rebuilt!.Ready);
        Assert.NotEqual(previous, await File.ReadAllBytesAsync(vectors, token));

        await fixture.Documents.DeleteAsync(id, token);
        Assert.False(File.Exists(vectors));
    }

    [Fact]
    [Trait("AC", "AC-S4")]
    public async Task PublishVectorFileAsync_LexicalRebuild_RejectsPreviousGeneration()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var index = fixture.Services.GetRequiredService<LuceneDocumentIndex>();
        string path = await fixture.WriteTextAsync("synthetic.txt", "Old version.", token);
        var first = await fixture.Indexing.IndexAsync(path, new() { BuildSemanticIndex = false }, null, token);
        Guid id = first.Document!.DocumentId;
        var (generation, _) = await index.GetFragmentGenerationAsync(id, token);
        string tmp = await fixture.WriteTextAsync("unpublished.tmp", "invalid", token);
        var second = await fixture.Indexing.IndexAsync(path, new(true) { BuildSemanticIndex = false }, null, token);
        Assert.Equal(id, second.Document!.DocumentId);
        Assert.NotEqual(generation, (await index.GetFragmentGenerationAsync(id, token)).Generation);
        Assert.False(await index.PublishVectorFileAsync(id, generation, tmp, token));
        Assert.True(File.Exists(tmp));
        Assert.False(File.Exists(index.GetVectorPath(id)));
    }

    [Fact]
    [Trait("AC", "AC-S4")]
    public async Task SearchAsync_CorruptVectors_RepairsOnceAndServesSearchDuringPublish()
    {
        var token = TestContext.Current.CancellationToken;
        var fake = new Embeddings { Pause = true };
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton<IEmbeddingGenerator>(fake));
        string path = await fixture.WriteTextAsync("synthetic.txt", "Rotate the valve.", token);
        var indexed = await fixture.Indexing.IndexAsync(path, new() { BuildSemanticIndex = false }, null, token);
        Guid id = indexed.Document!.DocumentId;
        var index = fixture.Services.GetRequiredService<LuceneDocumentIndex>();
        string vectors = index.GetVectorPath(id);
        await File.WriteAllBytesAsync(vectors, new byte[32], token);
        var query = new SearchQuery("Twist the spigot");
        Assert.True((await fixture.Search.SearchAsync(id, query, token)).Response!.NoRelevantResults);
        await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        var semantic = fixture.Services.GetRequiredService<SemanticIndex>();
        Assert.Null(await semantic.GetReadyAsync(id, token));
        Assert.Single((await fixture.Search.SearchAsync(id, new("valve"), token)).Response!.Results);
        var searches = Enumerable.Range(0, 16).Select(_ => fixture.Search.SearchAsync(id, query, token)).ToArray();
        fake.Release.TrySetResult();
        foreach (var response in await Task.WhenAll(searches))
        {
            Assert.Equal(SearchStatus.Succeeded, response.Status);
            Assert.True(response.Response!.NoRelevantResults || Assert.Single(response.Response.Results).SemanticOnly);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (await semantic.GetReadyAsync(id, timeout.Token) is null)
        {
            await Task.Delay(10, timeout.Token);
        }

        Assert.True(Assert.Single((await fixture.Search.SearchAsync(id, query, token)).Response!.Results).SemanticOnly);
        Assert.Equal(1, fake.EmbeddedFragments);
        Assert.True((await fixture.Documents.BuildSemanticIndexAsync(id, null, token))!.Ready);
        Assert.Equal(1, fake.Warmups);
        Assert.Equal(1, fake.EmbeddedFragments);
    }

    [Fact]
    public async Task RecoverInterruptedBuildsAsync_StaleVectorTemps_LeavesFreshAndUnrelatedFiles()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var directory = Directory.CreateDirectory(fixture.Paths.IndexesDirectory);
        string stale = Path.Combine(directory.FullName, $".vectors-{Guid.NewGuid():N}-{Guid.NewGuid():N}.tmp");
        string fresh = Path.Combine(directory.FullName, $".vectors-{Guid.NewGuid():N}-{Guid.NewGuid():N}.tmp");
        string other = Path.Combine(directory.FullName, ".vectors-not-ours.tmp");
        foreach (string file in new[] { stale, fresh, other })
        {
            await File.WriteAllTextAsync(file, "", token);
        }

        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-1));
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-1));
        await fixture.Services.GetRequiredService<DocumentLibrary>().RecoverInterruptedBuildsAsync(token);
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(other));
    }

    private sealed class RecordingProgress : IProgress<IndexingProgress>
    {
        public System.Collections.Concurrent.ConcurrentQueue<IndexingProgress> Values { get; } = new();
        public void Report(IndexingProgress value) => Values.Enqueue(value);
    }

    private sealed class Embeddings : IEmbeddingGenerator
    {
        public string ModelId { get; set; } = "first-model";
        public ModelStatus Status { get; set; } = ModelStatus.Ready;
        public int EmbeddedFragments { get; private set; }
        public int Warmups { get; private set; }

        public Task WarmUpAsync(string modelId, CancellationToken cancellationToken)
        {
            Warmups++;
            return Task.CompletedTask;
        }

        public bool DelayCancellation { get; init; }
        public bool Pause { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public float[]? QueryVector { get; init; }
        public AnswerBackend? Backend { get; init; }
        public EmbeddingModelInfo Inspect() => new(Status, ModelId, Backend);

        public async Task<float[][]?> EmbedFragmentsAsync(string modelId, IReadOnlyList<Fragment> fragments,
            CancellationToken cancellationToken)
        {
            EmbeddedFragments += fragments.Count;
            Entered.TrySetResult();
            if (Pause)
            {
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), DelayCancellation ? CancellationToken.None : cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }

            return fragments.Select(fragment => fragment.SectionPath.Headings.Contains("Beta")
                ? new float[] { 0, 1 } : new float[] { 1, 0 }).ToArray();
        }

        public Task<float[]?> EmbedQueryAsync(string modelId, string query, CancellationToken cancellationToken) =>
            Task.FromResult<float[]?>(QueryVector ?? (query == "orthogonal" ? [0, 1] : [1, 0]));
    }
}
