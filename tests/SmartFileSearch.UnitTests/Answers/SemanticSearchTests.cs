using System.Collections.Immutable;
using SmartFileSearch.Answers;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Core.Answers;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using Xunit;

namespace SmartFileSearch.UnitTests.Answers;

public sealed class SemanticSearchTests
{
    private static readonly int[] SemanticOrdinals = [1, 18, 19, 20, 21, 22];

    [Theory]
    [InlineData("как", false)]
    [InlineData("how to", false)]
    [InlineData("how   to\tsearch", true)]
    [InlineData("как настроить поиск", true)]
    [InlineData("keyword search", false)]
    [InlineData("valve? ", true)]
    public void IsQuestion_WordCountOrPunctuation_DistinguishesKeywords(string text, bool expected) =>
        Assert.Equal(expected, HybridSearchEngine.IsQuestion(text));

    [Fact]
    [Trait("AC", "AC-S1")]
    public void Fuse_CommonConceptOnly_ReducesOnlyLexicalPartAndKeepsCompleteMatches()
    {
        var common = Lexical(0);
        var complete = Lexical(1) with
        {
            Explanation = common.Explanation with
            {
                ConceptMatches = [common.Explanation.ConceptMatches[0],
                    new(1, "other", "other", MatchKind.Exact, 1) { AtIdfFloor = true }]
            }
        };
        var rare = Lexical(2) with
        {
            Explanation = common.Explanation with
            {
                ConceptMatches = [common.Explanation.ConceptMatches[0] with { AtIdfFloor = false }]
            }
        };
        var hits = HybridSearchEngine.Fuse([common, complete, rare], [NewFragment(0, "target")],
            [0.8f], 3, conceptCount: 2);
        Assert.Equal(0, Assert.Single(hits[0].FragmentIds));
        Assert.Equal(1d / 5 + 0.12 / 5, hits[0].Score, 12);
        Assert.Equal(1d / 6, hits[1].Score, 12);
        Assert.Equal(1d / 7, hits[2].Score, 12);
    }

    [Fact]
    public void UnmatchedTerms_RepeatedPartialMatches_KeepsOnlyMissingOriginalConceptsInOrder()
    {
        ImmutableArray<Concept> concepts = [new("register", ConceptKind.Term, false, []),
            new("incident", ConceptKind.Term, false, []), new("missing", ConceptKind.Term, false, []),
            new("parcel", ConceptKind.Term, false, [])];
        var first = Lexical(0);
        var second = Lexical(1) with
        {
            Explanation = first.Explanation with { ConceptMatches = [first.Explanation.ConceptMatches[0] with { ConceptIndex = 1 }] }
        };
        ImmutableArray<SearchResult> partial = [.. Enumerable.Repeat(first, 9), second];
        Assert.Equal("missing parcel", HybridSearchEngine.UnmatchedTerms(concepts, partial));
        Assert.Null(HybridSearchEngine.UnmatchedTerms(concepts, partial[1..]));
        Assert.Null(HybridSearchEngine.UnmatchedTerms(concepts[..2], partial));
        Assert.Equal("IP ID", HybridSearchEngine.UnmatchedTerms([.. concepts[..2],
            new("IP", ConceptKind.Term, false, []), new("to", ConceptKind.Term, false, []),
            new("ID", ConceptKind.Term, false, []), new("how", ConceptKind.Term, false, [])], partial));
    }

    [Fact]
    [Trait("AC", "AC-S4")]
    public async Task ResumeAsync_TornTail_RestoresVerifiedPrefixOnlyForSameModelAndGeneration()
    {
        using var directory = new VectorDirectory();
        var token = TestContext.Current.CancellationToken;
        Guid generation = Guid.NewGuid();
        var file = new VectorIndexFile(2, 4);
        file.Set(0, [1, 0]);
        file.Set(1, [0, 1]);
        await using (var output = File.Create(directory.Path))
        {
            await file.AppendBatchAsync(output, generation, "model", 0, 2, token);
            await file.AppendBatchAsync(output, generation, "model", 2, 2, token);
            output.SetLength(output.Length - 1);
        }

        await using var input = File.Open(directory.Path, FileMode.Open);
        var resumed = await VectorIndexFile.ResumeAsync(input, generation, "model", 4, token);
        Assert.Equal(2, resumed.Completed);
        Assert.Equal(1f, resumed.File!.Similarity(1, [0, 1]));
        Assert.Null((await VectorIndexFile.ResumeAsync(input, generation, "other", 4, token)).File);
        Assert.Equal(0, input.Length);
        await file.AppendBatchAsync(input, generation, "model", 0, 2, token);
        Assert.Null((await VectorIndexFile.ResumeAsync(input, Guid.NewGuid(), "model", 4, token)).File);
    }

    [Fact]
    [Trait("AC", "AC-S1")]
    public void MergeNeighbors_FocusOverlap_AssignsUniqueRanksAndUsesFullCosine()
    {
        var a = NewFragment(0, "A");
        var b = NewFragment(1, "B");
        var c = NewFragment(2, "C");
        var file = new VectorIndexFile(2, 3);
        file.Set(1, [.5f, .866f]);
        file.Set(2, [0, 1]);
        var merged = HybridSearchEngine.MergeNeighbors([(0, .8f), (1, .5f)], [(1, .9f), (2, .8f)], file, [1, 0]);
        Assert.Equal([1, 2, 0], merged.Select(hit => hit.Ordinal));
        var hits = HybridSearchEngine.Fuse([], [b, c, a], [.. merged.Select(hit => hit.Similarity)], 3, reservedSemantic: 2);
        Assert.Equal([1, 2, 3], hits.Select(hit => hit.Explanation.SemanticRank));
        Assert.Equal(.5f, hits[0].Explanation.SemanticSimilarity);
        Assert.Equal(RelevanceTier.Low, hits[0].RelevanceTier);
        Assert.Equal(1d / 5, hits[0].Score, 6);
    }

    [Theory]
    [Trait("AC", "AC-S7")]
    [InlineData(.5499f, RelevanceTier.Low)]
    [InlineData(.55f, RelevanceTier.Medium)]
    [InlineData(.6999f, RelevanceTier.Medium)]
    [InlineData(.70f, RelevanceTier.High)]
    public void Fuse_SemanticOnly_AssignsTiersBySimilarity(float similarity, RelevanceTier expected)
    {
        var hit = Assert.Single(HybridSearchEngine.Fuse([], [NewFragment(0, "a")], [similarity], 1));
        Assert.Equal(expected, hit.RelevanceTier);
    }

    [Fact]
    [Trait("AC", "AC-S7")]
    public void ApplyQuestionTiers_StrongerSemanticNeighbor_CapsOnlyUnsupportedHighWithoutReordering()
    {
        var fused = HybridSearchEngine.Fuse([Lexical(0), Lexical(1), Lexical(2)],
            [NewFragment(3, "a"), NewFragment(2, "b"), NewFragment(1, "c")], [.66f, .55f, .5499f], 4);
        var hits = HybridSearchEngine.ApplyQuestionTiers(fused, .66f);
        Assert.Equal(fused.Select(hit => (hit.FragmentIds, hit.Score)), hits.Select(hit => (hit.FragmentIds, hit.Score)));
        Assert.Equal(RelevanceTier.Medium, hits.Single(hit => hit.FragmentIds[0] == 0).RelevanceTier);
        Assert.Equal(RelevanceTier.Medium, hits.Single(hit => hit.FragmentIds[0] == 1).RelevanceTier);
        Assert.Equal(RelevanceTier.High, hits.Single(hit => hit.FragmentIds[0] == 2).RelevanceTier);
        Assert.Equal(RelevanceTier.Medium, hits.Single(hit => hit.SemanticOnly).RelevanceTier);
    }

    [Fact]
    [Trait("AC", "AC-S7")]
    public void ApplyQuestionTiers_NoStrongerNeighbor_PreservesLexicalHigh()
    {
        var fused = HybridSearchEngine.Fuse([Lexical(0)], [NewFragment(0, "a")], [.5f], 1);
        Assert.Equal(RelevanceTier.High, Assert.Single(HybridSearchEngine.ApplyQuestionTiers(fused, .5f)).RelevanceTier);
        Assert.Equal(RelevanceTier.High, Assert.Single(HybridSearchEngine.ApplyQuestionTiers([Lexical(0)], null)).RelevanceTier);
    }

    [Fact]
    public void DeleteCheckpoint_InaccessiblePath_DoesNotFailCleanup()
    {
        using var directory = new VectorDirectory();
        string path = Path.GetDirectoryName(directory.Path)!;
        SemanticIndex.DeleteCheckpoint(path);
        Assert.True(Directory.Exists(path));
    }

    [Fact]
    public async Task Inspect_MovedModelPreservesIdentity_MetadataChangeInvalidatesIt()
    {
        var token = TestContext.Current.CancellationToken;
        using var a = new VectorDirectory();
        using var b = new VectorDirectory();
        byte[] bytes = new byte[128];
        "GGUF"u8.CopyTo(bytes);
        bytes[4] = 3;
        await File.WriteAllBytesAsync(a.Path, bytes, token);
        File.Copy(a.Path, b.Path);
        using var first = new LlamaEmbeddingGenerator(new(a.Path), Path.GetFullPath, TimeProvider.System);
        using var second = new LlamaEmbeddingGenerator(new(b.Path), Path.GetFullPath, TimeProvider.System);
        string id = Assert.IsType<string>(first.Inspect().ModelId);
        Assert.Equal(id, second.Inspect().ModelId);
        var stamp = File.GetLastWriteTimeUtc(b.Path);
        bytes[100]++;
        await File.WriteAllBytesAsync(b.Path, bytes, token);
        File.SetLastWriteTimeUtc(b.Path, stamp);
        Assert.NotEqual(id, second.Inspect().ModelId);
    }

    [Fact]
    public void BuildParameters_Vulkan_DisablesSlowFlashKernelAndUsesFullBatch()
    {
        var parameters = NativeAnswerModel.BuildParameters("model.gguf", "CPU", "Vulkan0", 4, 999);
        Assert.False(parameters.FlashAttention);
        Assert.Equal(1024u, parameters.BatchSize);
        Assert.Equal(parameters.BatchSize, parameters.UBatchSize);
        Assert.Equal(999, parameters.GpuLayerCount);
        Assert.True(parameters.OpOffload);
        Assert.False(parameters.NoKqvOffload);
    }

    [Fact]
    [Trait("AC", "AC-S1")]
    public void Fuse_TwentyGenericLexicalMatches_SemanticLeaderRemainsFirst()
    {
        var lexical = Enumerable.Range(0, 20).Select(Lexical).ToImmutableArray();
        var neighbors = new[] { NewFragment(20, "target") }
            .Concat(Enumerable.Range(0, 20).Select(i => NewFragment(i, "generic"))).ToArray();
        var fused = HybridSearchEngine.Fuse(lexical, neighbors, Enumerable.Repeat(0.41f, 21).ToArray(), 10, conceptCount: 3);
        Assert.Equal(20, Assert.Single(fused[0].FragmentIds));
        Assert.True(fused[0].SemanticOnly);
        Assert.Null(fused[0].Explanation.LexicalRank);
        Assert.Equal(1, fused[0].Explanation.SemanticRank);
        Assert.Equal(1, fused[1].Explanation.LexicalRank);
        Assert.Equal(2, fused[1].Explanation.SemanticRank);
    }

    [Fact]
    public void Fuse_AnswerReservation_PreservesSixFusedAndFourDistinctSemanticSources()
    {
        var lexical = Enumerable.Range(0, 20).Select(Lexical).ToImmutableArray();
        var neighbors = SemanticOrdinals.Select(i => NewFragment(i, "candidate")).ToArray();
        var fused = HybridSearchEngine.Fuse(lexical, neighbors, [1, .9f, .8f, .7f, .6f, .5f], 10,
            semanticWeight: 0.002, reservedSemantic: 4, conceptCount: 2);
        Assert.Equal([0, 1, 2, 3, 4, 5, 18, 19, 20, 21], fused.Select(hit => Assert.Single(hit.FragmentIds)));
    }

    [Fact]
    public void WithinQuestionMargin_WeakAndStrongNeighbors_UsesBothFloorAndBestScore()
    {
        var weak = HybridSearchEngine.WithinQuestionMargin([(1, .37f), (2, .33f), (3, .32f)]);
        Assert.Equal([1, 2], weak.Select(hit => hit.Ordinal));
        var strong = HybridSearchEngine.WithinQuestionMargin([(1, .72f), (2, .63f), (3, .59f)]);
        Assert.Equal([1, 2], strong.Select(hit => hit.Ordinal));
        Assert.Empty(HybridSearchEngine.WithinQuestionMargin([(1, .329f)]));
    }

    private static SearchResult Lexical(int ordinal) => new([ordinal], "generic", new(0, 7), [new(0, 7)],
        new(0, 7), new([]), 10, RelevanceTier.High,
        new([new(0, "generic", "generic", MatchKind.Exact, 1) { AtIdfFloor = true }], 1, 1, 0, 0, 0, 0, false, 0));

    [Fact]
    [Trait("AC", "AC-S4")]
    public async Task ReadAsync_InvalidVersionWrongGenerationOrChecksum_ReturnsNoVectors()
    {
        var token = TestContext.Current.CancellationToken;
        using var directory = new VectorDirectory();
        Guid generation = Guid.NewGuid();
        var vectors = new VectorIndexFile(2, 2);
        vectors.Set(0, [0, 1]);
        vectors.Set(1, [1, 0]);
        await vectors.WriteAsync(directory.Path, generation, "test-model", token);
        var restored = await VectorIndexFile.ReadAsync(directory.Path, generation, "test-model", 2, token);
        Assert.Equal((1, 1f), Assert.Single(restored!.Top([1, 0], 50, 0.5f, token)));
        Assert.Null(await VectorIndexFile.ReadAsync(directory.Path, Guid.NewGuid(), "test-model", 2, token));
        Assert.Null(await VectorIndexFile.ReadAsync(directory.Path, generation, "other-model", 2, token));

        byte[] bytes = await File.ReadAllBytesAsync(directory.Path, token);
        await File.WriteAllBytesAsync(directory.Path, bytes[..^1], token);
        Assert.Null(await VectorIndexFile.ReadAsync(directory.Path, generation, "test-model", 2, token));
        await File.WriteAllBytesAsync(directory.Path, bytes.Concat(new byte[1]).ToArray(), token);
        Assert.Null(await VectorIndexFile.ReadAsync(directory.Path, generation, "test-model", 2, token));
        bytes[4]++;
        await File.WriteAllBytesAsync(directory.Path, bytes, token);
        Assert.Null(await VectorIndexFile.ReadAsync(directory.Path, generation, "test-model", 2, token));
        bytes[4]--;
        bytes[^1] ^= 0x01;
        await File.WriteAllBytesAsync(directory.Path, bytes, token);
        Assert.Null(await VectorIndexFile.ReadAsync(directory.Path, generation, "test-model", 2, token));
    }

    [Fact]
    [Trait("AC", "AC-S1")]
    public void Fuse_MergedLexicalAndSemanticRankings_CountsOverlapOnceAndKeepsEvidence()
    {
        var fragment = NewFragment(4, "rotate valve");
        var location = fragment.Location;
        var lexical = new SearchResult([4, 5], fragment.Text, new(0, 12), [new(0, 6)], location,
            new([]), 10, RelevanceTier.High, new([], 1, 1, 0, 0, 0, 0, false, 0));
        var hits = HybridSearchEngine.Fuse([lexical],
            [NewFragment(2, "turn the tap"), fragment, NewFragment(5, "open spigot")], [0.98f, 0.9f, 0.8f], 10, conceptCount: 2);
        Assert.Collection(hits,
            hit =>
            {
                Assert.Equal([4, 5], hit.FragmentIds);
                Assert.Equal(1d / 5 + 1d / 6, hit.Score, 12);
                Assert.Equal(1, hit.Explanation.LexicalRank);
                Assert.Equal(2, hit.Explanation.SemanticRank);
                Assert.Equal(0.9f, hit.Explanation.SemanticSimilarity);
                Assert.False(hit.SemanticOnly);
                Assert.Equal(new TextRange(0, 6), Assert.Single(hit.Highlights));
            },
            hit =>
            {
                Assert.Equal(2, Assert.Single(hit.FragmentIds));
                Assert.True(hit.SemanticOnly);
                Assert.Empty(hit.Highlights);
            });
    }

    [Fact]
    [Trait("AC", "AC-S1")]
    public async Task EmbedFragmentsAsync_RealModelConfigured_MatchesBatchOrderAndNormalizesVectors()
    {
        string? path = Environment.GetEnvironmentVariable("SFS_EMBEDDING_MODEL");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(path), "SFS_EMBEDDING_MODEL is unset.");
        using var generator = new LlamaEmbeddingGenerator(new(path!, CpuOnly: true), Path.GetFullPath, TimeProvider.System);
        var token = TestContext.Current.CancellationToken;
        var model = generator.Inspect();
        Assert.Equal(ModelStatus.Ready, model.Status);
        var first = NewFragment(0, "A swift brown fox leaps high.");
        var second = NewFragment(1, "International finance is regulated through central banks.");
        var batch = await generator.EmbedFragmentsAsync(model.ModelId!, [first, second], token);
        var single = await generator.EmbedFragmentsAsync(model.ModelId!, [first], token);
        Assert.Equal(2, batch!.Length);
        Assert.InRange(Cosine(batch[0], Assert.Single(single!)), 0.999f, 1.001f);
        Assert.InRange(Cosine(batch[0], batch[1]), -1f, 0.98f);
        Assert.InRange(System.Numerics.Tensors.TensorPrimitives.Norm(batch[0]), 0.999f, 1.001f);
        Assert.Equal(AnswerBackend.Cpu, generator.Inspect().Backend);
    }

    private static float Cosine(float[] first, float[] second) =>
        System.Numerics.Tensors.TensorPrimitives.CosineSimilarity(first, second);

    private static Fragment NewFragment(int ordinal, string text) =>
        new(ordinal, Guid.Empty, text, new([]), "", new(0, text.Length), null, null, 2);

    private sealed class VectorDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sfs-test-vectors-");
        public string Path => System.IO.Path.Combine(_directory.FullName, "vectors.bin");
        public void Dispose()
        {
            File.Delete(Path);
            _directory.Delete();
        }
    }
}
