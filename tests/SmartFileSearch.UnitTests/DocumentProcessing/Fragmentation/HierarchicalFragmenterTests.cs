using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Options;
using SmartFileSearch.DocumentProcessing.Fragmentation;
using Xunit;

namespace SmartFileSearch.UnitTests.DocumentProcessing.Fragmentation;

public sealed class HierarchicalFragmenterTests(ITestOutputHelper output)
{
    private static readonly Guid DocumentId = new("92781f4e-fc45-4882-9827-85a32ad10c10");

    [Fact]
    [Trait("AC", "AC-09")]
    [Trait("AC", "AC-28")]
    public async Task FragmentAsync_RegularBlocksWithNewChapter_PreservesSlicesSizesAndOverlap()
    {
        var chapter = new SectionPath(["Глава"]);
        var next = new SectionPath(["Next"]);
        var paragraph = string.Join(' ', Enumerable.Repeat(Words(25) + ".", 4));
        var blocks = MakeBlocks(
            new("Глава", chapter, 1),
            new(paragraph, chapter), new(paragraph, chapter), new(paragraph, chapter),
            new(paragraph, chapter), new(paragraph, chapter), new(paragraph, chapter),
            new(paragraph, chapter), new(paragraph, chapter), new(paragraph, chapter),
            new("Next", next, 1), new(Words(10), next));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        fragments.Should().HaveCount(4);
        fragments.Take(3).Should().OnlyContain(fragment => fragment.WordCount >= 200 && fragment.WordCount <= 500);
        fragments[0].Text.Should().StartWith("Глава\n");
        fragments[3].Text.Should().StartWith("Next\n");
        fragments[3].WordCount.Should().Be(11);
        fragments[3].Location.CharStart.Should().Be(blocks[10].Location.CharStart);
        fragments[2].Location.CharEnd.Should().BeLessThan(fragments[3].Location.CharStart);
        for (var index = 1; index < 3; index++)
        {
            var previous = fragments[index - 1];
            var current = fragments[index];
            var overlapStart = (int)(current.Location.CharStart - previous.Location.CharStart);
            var overlap = previous.Text[overlapStart..];
            current.Text.Should().StartWith(overlap);
            overlap.Should().Be($"{Words(25)}. {Words(25)}.");
            ((double)overlap.Split(' ').Length / previous.WordCount).Should().BeInRange(0.10, 0.25);
        }
    }

    [Fact]
    [Trait("AC", "AC-09")]
    [Trait("AC", "AC-10")]
    public async Task FragmentAsync_ShortSiblingSectionsAndRepeatedChapterTitle_MergesOnlyWithinChapter()
    {
        var chapter = new SectionPath(["Same"]);
        var first = new SectionPath(["Same", "Alpha"]);
        var second = new SectionPath(["Same", "Beta"]);
        var blocks = MakeBlocks(
            new("Same", chapter, 1), new(Words(199), chapter),
            new("Alpha", first, 2), new(Words(18), first),
            new("Beta", second, 2), new(Words(180), second),
            new("Same", chapter, 1), new("Final words.", chapter));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.WordCount).Should().Equal(200, 200, 3);
        fragments.Select(fragment => fragment.HeadingText).Should().Equal("Same", "Alpha", "Same");
        fragments[1].SectionPath.Should().Be(first);
        fragments[1].Text.Should().Contain("\nBeta\n");
        fragments[2].Location.CharStart.Should().Be(blocks[6].Location.CharStart);
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_SiblingHeadingsWithoutChapter_StaysSeparate()
    {
        var blocks = MakeBlocks(new("One", new(["One"]), 2), new("Two", new(["Two"]), 2));

        var fragments = await CollectAsync(blocks);

        fragments.Select(fragment => fragment.Text).Should().Equal("One", "Two");
    }

    [Fact]
    [Trait("AC", "AC-10")]
    public async Task FragmentAsync_MixedSourceCoordinates_CombinesLocationsInReadingOrder()
    {
        var path = new SectionPath(["Chapter", "Heading"]);
        var first = new PdfRegion(4, 0, 0, 10, 10);
        var second = new PdfRegion(2, 0, 0, 20, 20);
        Block[] blocks =
        [
            new(BlockKind.Heading, "Heading", new(0, 7, 4, 5, 7, 8, 3, [first]), path, 2),
            new(BlockKind.Paragraph, "Body", new(8, 12, paragraphIndex: 4), path),
            new(BlockKind.Paragraph, "Tail", new(13, 17, 2, 3, 4, 10, 5, [second]), path)
        ];

        var fragment = (await CollectAsync(blocks)).Should().ContainSingle().Subject;

        fragment.Location.Should().BeEquivalentTo(new SourceLocation(0, 17, 2, 5, 4, 10, 3, [first, second]));
        fragment.SectionPath.Should().Be(path);
        fragment.HeadingText.Should().Be("Heading");
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_OversizeBlock_SplitsWholeSentencesAndFallsBackToWordBoundaries()
    {
        var path = new SectionPath([]);
        var text = $"  {Words(4)}. \t{Words(4)}! {Words(10)}?  ";
        var blocks = MakeBlocks(new BlockInput(text, path, null));
        var options = new ChunkingOptions { MinWords = 3, TargetWords = 4, MaxWords = 6, Overlap = 0 };

        var fragments = await CollectAsync(blocks, options);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.WordCount).Should().Equal(4, 4, 6, 4);
        fragments.Select(fragment => fragment.Text).Should().Equal(
            $"  {Words(4)}. \t", $"{Words(4)}! ", $"{Words(6)} ", $"{Words(4)}?  ");
        string.Concat(fragments.Select(fragment => fragment.Text)).Should().Be(text);
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_WhitespaceTokensWithUnicodeAndPunctuation_CountsOnlyLetterOrDigitTokens()
    {
        var blocks = MakeBlocks(new BlockInput("!!!\t слово-42 \u00a0—\n 𐐀  (5)  ☀ 1,5", new([]), null));

        var fragment = (await CollectAsync(blocks)).Should().ContainSingle().Subject;

        fragment.WordCount.Should().Be(4);
        fragment.Text.Should().Be(blocks[0].Text);
    }

    [Fact]
    [Trait("AC", "AC-28")]
    public async Task FragmentAsync_TargetAndOverlapCustomized_KeepsAtLeastOneWholeSentenceWhenItFits()
    {
        var path = new SectionPath([]);
        var blocks = MakeBlocks(new("One two. Three four.", path), new("Five six.", path), new("Seven eight.", path));
        var options = new ChunkingOptions { MinWords = 2, TargetWords = 4, MaxWords = 6, Overlap = 0.01 };

        var fragments = await CollectAsync(blocks, options);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.Text).Should().Equal(
            "One two. Three four.", "Three four.\nFive six.", "Five six.\nSeven eight.");
    }

    [Fact]
    [Trait("AC", "AC-28")]
    public async Task FragmentAsync_OverlapWouldForceShortFragment_PrioritizesNewText()
    {
        var path = new SectionPath([]);
        var lead = $"{Words(40)}. {Words(40)}. {Words(20)}.";
        var blocks = MakeBlocks(new(lead, path), new(Words(45), path), new(Words(112), path));
        var options = new ChunkingOptions { MinWords = 80, TargetWords = 100, MaxWords = 160, Overlap = 0.15 };

        var fragments = await CollectAsync(blocks, options);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.WordCount).Should().Equal(100, 157);
        fragments[1].Location.CharStart.Should().Be(blocks[1].Location.CharStart);
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_RepeatedRuns_ProducesIdenticalFragmentsAndOrdinalNeighbors()
    {
        var path = new SectionPath(["Chapter"]);
        var blocks = MakeBlocks(new("Chapter", path, 1), new(Words(300), path), new(Words(500), path), new("Tail.", path));

        var first = await CollectAsync(blocks);
        var second = await CollectAsync(blocks);

        first.Should().HaveCount(3);
        second.Should().Equal(first);
        for (var index = 0; index < first.Count; index++)
        {
            first[index].DocumentId.Should().Be(DocumentId);
            first[index].FragmentId.Should().Be(index);
            first[index].PrevId.Should().Be(index == 0 ? null : index - 1);
            first[index].NextId.Should().Be(index == first.Count - 1 ? null : index + 1);
        }
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_EmptySource_ProducesNoFragments()
    {
        (await CollectAsync([])).Should().BeEmpty();
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_InvalidOptions_ThrowsWithEveryValidationErrorBeforeReadingSource()
    {
        var options = new ChunkingOptions { MinWords = 10, TargetWords = 5, MaxWords = 4, Overlap = double.NaN };
        var read = false;
        using var cancellation = new CancellationTokenSource();
        await using var iterator = new HierarchicalFragmenter()
            .FragmentAsync(DocumentId, Generate(1, () => read = true), options, cancellation.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        var failure = await Assert.ThrowsAsync<ArgumentException>(async () => await iterator.MoveNextAsync());

        failure.ParamName.Should().Be(nameof(options));
        foreach (var error in options.Validate())
        {
            failure.Message.Should().Contain(error);
        }

        read.Should().BeFalse();
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_SourceIgnoresCancellation_StopsBetweenBlocks()
    {
        using var cancellation = new CancellationTokenSource();
        var count = 0;
        var blocks = Generate(100, () =>
        {
            if (++count == 5)
            {
                cancellation.Cancel();
            }
        });
        var iterator = new HierarchicalFragmenter().FragmentAsync(DocumentId, blocks, new(), cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var fragment in iterator)
            {
                _ = fragment;
            }
        });
        count.Should().Be(5);
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_SourceBlocksMidSection_YieldsFragmentBeforeSourceFinishes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var iterator = new HierarchicalFragmenter()
            .FragmentAsync(DocumentId, WaitAfterBlocks(gate.Task, blocked, timeout.Token), new(), timeout.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        try
        {
            (await iterator.MoveNextAsync().AsTask().WaitAsync(timeout.Token)).Should().BeTrue();
            iterator.Current.NextId.Should().Be(1);
            blocked.Task.IsCompleted.Should().BeFalse();
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_FiftyThousandBlocks_RetainsBoundedInputAndReportsThroughput()
    {
        const int blockCount = 50_000;
        using var cancellation = new CancellationTokenSource();
        var probe = new BlockProbe();
        var watch = Stopwatch.StartNew();
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var fragmentCount = 0;
        long lastEnd = 0;
        await foreach (var fragment in new HierarchicalFragmenter().FragmentAsync(
            DocumentId, Generate(blockCount, probe: probe), new(), cancellation.Token))
        {
            fragmentCount++;
            lastEnd = fragment.Location.CharEnd;
        }

        watch.Stop();
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        output.WriteLine($"{blockCount:N0} blocks, {fragmentCount:N0} fragments in {watch.Elapsed.TotalMilliseconds:N0} ms. " +
            $"{probe.MaxLive:N0} of {BlockProbe.SampleSize:N0} sampled block objects alive after full GC. " +
            $"{allocated / 1024.0 / 1024.0:F1} MiB process-wide managed allocation.");
        fragmentCount.Should().BeGreaterThan(1_000);
        lastEnd.Should().Be((long)blockCount * (GeneratedText.Length + 1) - 1);
        probe.SampleCount.Should().Be(5);
        probe.MaxLive.Should().BeLessThan(64);
    }

    private static readonly string GeneratedText = $"{Words(25)}. {Words(25)}.";

    private static async IAsyncEnumerable<Block> Generate(int count, Action? onRead = null, BlockProbe? probe = null)
    {
        await Task.CompletedTask;
        var path = new SectionPath([]);
        for (var index = 0; index < count; index++)
        {
            onRead?.Invoke();
            var start = (long)index * (GeneratedText.Length + 1);
            var block = new Block(BlockKind.Paragraph, GeneratedText, new SourceLocation(start, start + GeneratedText.Length), path);
            probe?.Observe(index, block);
            yield return block;
        }
    }

    private static async IAsyncEnumerable<Block> WaitAfterBlocks(
        Task gate, TaskCompletionSource blocked, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var block in Generate(7))
        {
            yield return block;
        }

        blocked.SetResult();
        await gate.WaitAsync(cancellationToken);
    }

    private static async Task<List<Fragment>> CollectAsync(Block[] blocks, ChunkingOptions? options = null)
    {
        var results = new List<Fragment>();
        await foreach (var fragment in new HierarchicalFragmenter().FragmentAsync(
            DocumentId, Stream(blocks), options ?? new(), TestContext.Current.CancellationToken))
        {
            results.Add(fragment);
        }

        return results;
    }

    private static async IAsyncEnumerable<Block> Stream(Block[] blocks)
    {
        await Task.CompletedTask;
        foreach (var block in blocks)
        {
            yield return block;
        }
    }

    private static Block[] MakeBlocks(params BlockInput[] inputs)
    {
        var start = 0;
        var blocks = new Block[inputs.Length];
        for (var index = 0; index < inputs.Length; index++)
        {
            var input = inputs[index];
            var end = start + input.Text.Length;
            blocks[index] = new Block(input.Level is null ? BlockKind.Paragraph : BlockKind.Heading,
                input.Text, new SourceLocation(start, end, paragraphIndex: index), input.Path, input.Level);
            start = end + 1;
        }

        return blocks;
    }

    private static void AssertSlices(Block[] blocks, List<Fragment> fragments)
    {
        var canonical = string.Join('\n', blocks.Select(block => block.Text));
        foreach (var fragment in fragments)
        {
            fragment.Text.Should().Be(canonical[(int)fragment.Location.CharStart..(int)fragment.Location.CharEnd]);
        }
    }

    private static string Words(int count) => string.Join(' ', Enumerable.Repeat("word", count));

    private sealed record BlockInput(string Text, SectionPath Path, int? Level = null);

    private sealed class BlockProbe
    {
        internal const int SampleSize = 10_000;
        private readonly List<WeakReference<Block>> _recent = [];

        internal int MaxLive { get; private set; }
        internal int SampleCount { get; private set; }

        internal void Observe(int index, Block block)
        {
            _recent.Add(new WeakReference<Block>(block));
            if ((index + 1) % SampleSize != 0)
            {
                return;
            }

            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            MaxLive = Math.Max(MaxLive, _recent.Count(reference => reference.TryGetTarget(out _)));
            SampleCount++;
            _recent.Clear();
        }
    }
}

