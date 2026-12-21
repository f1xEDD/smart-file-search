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
        var fused = HybridSearchEngine.Fuse(lexical, neighbors, Enumerable.Repeat(0.41f, 21).ToArray(), 10);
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
            semanticWeight: 0.002, reservedSemantic: 4);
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
        new([new(0, "generic", "generic", MatchKind.Exact, 1)], 1, 1, 0, 0, 0, 0, false, 0));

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
            [NewFragment(2, "turn the tap"), fragment, NewFragment(5, "open spigot")], [0.98f, 0.9f, 0.8f], 10);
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
