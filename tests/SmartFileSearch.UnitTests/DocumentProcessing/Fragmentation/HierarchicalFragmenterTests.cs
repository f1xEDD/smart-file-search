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
    public async Task FragmentAsync_RegularBlocksWithNewChapter_PreservesSlicesSizesAndOverlap()
    {
        var chapter = new SectionPath(["Глава"]);
        var next = new SectionPath(["Next"]);
        var paragraph = string.Join(' ', Enumerable.Repeat(Words(25) + ".", 4));
        var blocks = MakeBlocks(
            new("Глава", new([]), 1),
            new(paragraph, chapter), new(paragraph, chapter), new(paragraph, chapter),
            new(paragraph, chapter), new(paragraph, chapter), new(paragraph, chapter),
            new(paragraph, chapter), new(paragraph, chapter), new(paragraph, chapter),
            new("Next", new([]), 1), new(Words(10), next));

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
            new("Same", new([]), 2), new(Words(199), chapter),
            new("Alpha", chapter, 3), new(Words(18), first),
            new("Beta", chapter, 3), new(Words(180), second),
            new("Same", new([]), 2), new("Final words.", chapter));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.WordCount).Should().Equal(200, 200, 3);
        fragments.Select(fragment => fragment.HeadingText).Should().Equal("Same", "Alpha\nBeta", "Same");
        fragments[1].SectionPath.Headings.Should().Equal("Same");
        fragments[1].Text.Should().Contain("\nBeta\n");
        fragments[2].Location.CharStart.Should().Be(blocks[6].Location.CharStart);
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_HeadingOnlySource_ProducesNoFragments()
    {
        var blocks = MakeBlocks(new("One", new([]), 2), new("Two", new([]), 2));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        fragments.Should().BeEmpty();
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
            new(BlockKind.Heading, "Heading", new(0, 7, 4, 5, 7, 8, 3, [first]), new(["Chapter"]), 2),
            new(BlockKind.Paragraph, "Body", new(8, 12, paragraphIndex: 4), path),
            new(BlockKind.Paragraph, "Tail", new(13, 17, 2, 3, 4, 10, 5, [second]), path)
        ];

        var fragments = await CollectAsync(blocks);
        AssertSlices(blocks, fragments);
        var fragment = fragments.Should().ContainSingle().Subject;

        fragment.Location.Should().BeEquivalentTo(new SourceLocation(0, 17, 2, 5, 4, 10, 3, [first, second]));
        fragment.SectionPath.Headings.Should().Equal(path.Headings);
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

        var fragments = await CollectAsync(blocks);
        AssertSlices(blocks, fragments);
        var fragment = fragments.Should().ContainSingle().Subject;

        fragment.WordCount.Should().Be(4);
        fragment.Text.Should().Be(blocks[0].Text);
    }

    [Fact]
    public async Task FragmentAsync_SentenceExceedsOverlapBudget_DropsOverlap()
    {
        var path = new SectionPath([]);
        var blocks = MakeBlocks(new("One two. Three four.", path), new("Five six.", path), new("Seven eight.", path));
        var options = new ChunkingOptions { MinWords = 2, TargetWords = 4, MaxWords = 6, Overlap = 0.01 };

        var fragments = await CollectAsync(blocks, options);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.Text).Should().Equal(
            "One two. Three four.", "Five six.\nSeven eight.");
    }

    [Fact]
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


    [Theory]
    [InlineData(4, 0)]
    [InlineData(5, 5)]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_OverlapComparedWithNewText_RespectsHalfOfNextFragment(int nextWords, int expectedOverlap)
    {
        var path = new SectionPath([]);
        var blocks = MakeBlocks(new($"{Words(15)}. {Words(5)}.", path), new($"{Words(nextWords)}.", path));
        var options = new ChunkingOptions { MinWords = 2, TargetWords = 20, MaxWords = 27, Overlap = 0.4 };

        var fragments = await CollectAsync(blocks, options);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.WordCount).Should().Equal(20, nextWords + expectedOverlap);
        (fragments[0].Location.CharEnd - fragments[1].Location.CharStart).Should()
            .Be(expectedOverlap == 0 ? -1 : Words(expectedOverlap).Length + 1);
    }

    [Theory]
    [InlineData(100, 1)]
    [InlineData(250, 2)]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_OversizedOverlapSentence_PreservesNewTextWithoutOverlap(int lastWords, int fragmentCount)
    {
        var path = new SectionPath([]);
        var blocks = MakeBlocks(new($"{Words(50)}.", path), new($"{Words(250)}.", path),
            new("Short tail.", path), new($"{Words(lastWords)}.", path));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        fragments.Should().HaveCount(fragmentCount);
        fragments.Sum(fragment => fragment.WordCount).Should().Be(302 + lastWords);
        if (fragmentCount == 2)
        {
            fragments[0].Location.CharEnd.Should().BeLessThan(fragments[1].Location.CharStart);
        }
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_ShortTailBeforeSectionBoundary_AppendsTailToPendingWindow()
    {
        var blocks = MakeBlocks(new(Words(300), new(["First"])), new(Words(20), new(["First"])),
            new(Words(200), new(["Second"])));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.WordCount).Should().Equal(320, 200);
        fragments[0].Location.CharEnd.Should().Be(blocks[1].Location.CharEnd);
        fragments[1].Location.CharStart.Should().Be(blocks[2].Location.CharStart);
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_ShortWindowBetweenLargeBlocks_FillsWindowWithoutOverlap()
    {
        var path = new SectionPath([]);
        var blocks = MakeBlocks(new(Words(490), path), new(Words(20), path), new(Words(490), path));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.WordCount).Should().Equal(490, 500, 10);
        fragments[1].Location.CharStart.Should().Be(blocks[1].Location.CharStart);
        fragments[2].Location.CharStart.Should().Be(fragments[1].Location.CharEnd);
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_HeadingBeforeMaximumBlock_IncludesHeadingWithBody()
    {
        var blocks = MakeBlocks(new("Ch1", new([]), 1), new(Words(500), new(["Ch1"])));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.WordCount).Should().Equal(500, 1);
        fragments[0].Text.Should().StartWith("Ch1\nword");
        fragments[0].SectionPath.Headings.Should().Equal("Ch1");
        fragments[1].HeadingText.Should().Be("Ch1");
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_PathChangesWithoutHeading_EndsSectionWithoutOverlap()
    {
        var blocks = MakeBlocks(new(Words(100) + ".", new(["Ch1"])), new(Words(100) + ".", new(["Ch2"])),
            new(Words(150) + ".", new(["Ch2"])));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.WordCount).Should().Equal(100, 250);
        fragments[1].Location.CharStart.Should().Be(blocks[1].Location.CharStart);
        fragments[1].SectionPath.Headings.Should().Equal("Ch2");
    }

    [Fact]
    [Trait("AC", "AC-10")]
    public async Task FragmentAsync_PdfStyleHeadingPath_IncludesHeadingInSectionPath()
    {
        var blocks = MakeBlocks(new("Ch1", new([]), 1), new("Some words.", new(["Ch1"])));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        var fragment = fragments.Should().ContainSingle().Subject;
        fragment.SectionPath.Headings.Should().Equal("Ch1");
        fragment.HeadingText.Should().Be("Ch1");
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_OnlyLevelTwoAndThreeHeadings_MergesSiblingsWithinLevelTwoChapter()
    {
        var blocks = MakeBlocks(
            new("Chapter", new([]), 2), new(Words(199), new(["Chapter"])),
            new("First", new(["Chapter"]), 3), new(Words(20), new(["Chapter", "First"])),
            new("Second", new(["Chapter"]), 3), new(Words(20), new(["Chapter", "Second"])),
            new("Next", new([]), 2), new("Some words.", new(["Next"])));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.HeadingText).Should().Equal("Chapter", "First\nSecond", "Next");
        fragments[1].SectionPath.Headings.Should().Equal("Chapter");
    }


    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_InitialTitleWithIntroduction_SeparatesSecondLevelChapters()
    {
        var blocks = MakeBlocks(
            new("Title", new([]), 1), new("Introduction.", new(["Title"])),
            new("First", new(["Title"]), 2), new("First body.", new(["Title", "First"])),
            new("Second", new(["Title"]), 2), new("Second body.", new(["Title", "Second"])));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.HeadingText).Should().Equal("Title", "First", "Second");
        fragments[1].SectionPath.Headings.Should().Equal("Title", "First");
        fragments[2].SectionPath.Headings.Should().Equal("Title", "Second");
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_SecondTitleLevelHeading_RestoresTopLevelChapters()
    {
        var blocks = MakeBlocks(
            new("Title", new([]), 1),
            new("First", new(["Title"]), 2), new("First body.", new(["Title", "First"])),
            new("Second", new(["Title"]), 2), new("Second body.", new(["Title", "Second"])),
            new("Other", new([]), 1),
            new("Third", new(["Other"]), 2), new("Third body.", new(["Other", "Third"])),
            new("Fourth", new(["Other"]), 2), new("Fourth body.", new(["Other", "Fourth"])));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.HeadingText).Should().Equal("Title\nFirst", "Second", "Other\nThird\nFourth");
        fragments[0].SectionPath.Headings.Should().Equal("Title", "First");
        fragments[1].SectionPath.Headings.Should().Equal("Title", "Second");
        fragments[2].SectionPath.Headings.Should().Equal("Other");
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_TwoThousandZeroWordRows_ChunksByCharacterLimit()
    {
        var blocks = MakeBlocks(Enumerable.Repeat(new BlockInput("— | —", new([])), 2_000).ToArray());
        var options = new ChunkingOptions();

        var fragments = await CollectAsync(blocks, options);

        AssertSlices(blocks, fragments);
        fragments.Should().HaveCount(2).And.OnlyContain(fragment =>
            fragment.WordCount == 0 && fragment.Text.Length <= options.MaxChars);
        string.Join('\n', fragments.Select(fragment => fragment.Text)).Should().Be(string.Join('\n', blocks.Select(block => block.Text)));
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_TwoHundredThousandUnitToken_SplitsWithoutBreakingSurrogatePairs()
    {
        var text = string.Concat(Enumerable.Repeat("𐐀x", 66_667))[..200_000];
        var blocks = MakeBlocks(new BlockInput(text, new([])));
        var options = new ChunkingOptions { MaxChars = 5_999 };

        var fragments = await CollectAsync(blocks, options);

        AssertSlices(blocks, fragments);
        fragments.Should().OnlyContain(fragment => fragment.Text.Length <= options.MaxChars && fragment.WordCount == 1 &&
            !char.IsLowSurrogate(fragment.Text[0]) && !char.IsHighSurrogate(fragment.Text[fragment.Text.Length - 1]));
        string.Concat(fragments.Select(fragment => fragment.Text)).Should().Be(text);
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(0, 4)]
    [InlineData(0, 1)]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_NonCanonicalOffsets_RejectsInitialOffsetGapAndOverlap(int firstStart, int? nextStart)
    {
        var path = new SectionPath([]);
        var blocks = new List<Block> { new(BlockKind.Paragraph, "ab", new(firstStart, firstStart + 2), path) };
        if (nextStart is { } start)
        {
            blocks.Add(new Block(BlockKind.Paragraph, "cd", new(start, start + 2), path));
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CollectAsync([.. blocks]));
        error.Message.Should().Contain("Expected a block at offset");
    }

    [Theory]
    [InlineData(30, 25, 26)]
    [InlineData(31, 31, 21)]
    [Trait("AC", "AC-10")]
    public async Task FragmentAsync_SplitBlock_RecomputesLinesOnlyForExactSpan(int sourceLineEnd, int firstLineEnd, int secondLineStart)
    {
        var text = string.Join('\n', Enumerable.Repeat("Row value.", 10));
        var region = new PdfRegion(2, 0, 0, 10, 10);
        Block[] blocks = [new(BlockKind.Paragraph, text, new(0, text.Length, 2, 3, 21, sourceLineEnd, regions: [region]), new([]))];
        var options = new ChunkingOptions { MinWords = 5, TargetWords = 10, MaxWords = 10 };

        var fragments = await CollectAsync(blocks, options);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.Location.LineStart).Should().Equal(21, secondLineStart);
        fragments.Select(fragment => fragment.Location.LineEnd).Should().Equal(firstLineEnd, sourceLineEnd);
        fragments.Should().OnlyContain(fragment => fragment.Location.PageStart == 2 && fragment.Location.PageEnd == 3);
        fragments.Select(fragment => fragment.Location.Regions.Single()).Should().Equal(region, region);
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_RepeatedRuns_ProducesIdenticalFragmentsAndOrdinalNeighbors()
    {
        var path = new SectionPath(["Chapter"]);
        var blocks = MakeBlocks(new("Chapter", new([]), 1), new(Words(300), path), new(Words(500), path), new("Tail.", path));

        var first = await CollectAsync(blocks);
        var second = await CollectAsync(blocks);

        AssertSlices(blocks, first);
        AssertSlices(blocks, second);
        first.Should().HaveCount(3);
        second.Should().BeEquivalentTo(first, comparison => comparison.WithStrictOrdering());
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
        var fragments = await CollectAsync([]);

        AssertSlices([], fragments);
        fragments.Should().BeEmpty();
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
            var source = MakeBlocks(Enumerable.Repeat(new BlockInput(GeneratedText, new([])), 13).ToArray());
            AssertSlices(source, [iterator.Current]);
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
            watch.Stop();
            AssertSlices(GeneratedText, fragment);
            watch.Start();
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



    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_PathChangesWithinChapter_DoesNotOverlapAcrossSections()
    {
        var first = $"{Words(250)}. {Words(50)}.";
        var blocks = MakeBlocks(new(first, new(["Chapter", "First"])), new(Words(300), new(["Chapter", "Second"])));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        fragments.Select(fragment => fragment.WordCount).Should().Equal(300, 300);
        fragments[1].Location.CharStart.Should().Be(blocks[1].Location.CharStart);
    }

    [Fact]
    [Trait("AC", "AC-10")]
    public async Task FragmentAsync_RepeatedSiblingHeadingText_ListsDistinctHeadingsInSourceOrder()
    {
        var blocks = MakeBlocks(new("First", new(["Chapter"]), 2), new("Body.", new(["Chapter", "First"])),
            new("Second", new(["Chapter"]), 2), new("More.", new(["Chapter", "Second"])),
            new("First", new(["Chapter"]), 2), new("Tail.", new(["Chapter", "First"])));

        var fragments = await CollectAsync(blocks);

        AssertSlices(blocks, fragments);
        var fragment = fragments.Should().ContainSingle().Subject;
        fragment.HeadingText.Should().Be("First\nSecond");
        fragment.SectionPath.Headings.Should().Equal("Chapter");
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_MaxCharsBelowSurrogatePair_RejectsUnrepresentableFragment()
    {
        var blocks = MakeBlocks(new BlockInput("𐐀", new([])));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CollectAsync(blocks, new ChunkingOptions { MaxChars = 1 }));

        error.Message.Should().Contain("surrogate pair");
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public async Task FragmentAsync_SeededHierarchicalDocuments_PreservesCoverageAndFragmentInvariants()
    {
        var random = new Random(13_417);
        for (var document = 0; document < 1_200; document++)
        {
            var options = new ChunkingOptions
            {
                MinWords = random.Next(8, 20),
                TargetWords = random.Next(20, 35),
                MaxWords = random.Next(35, 60),
                MaxChars = random.Next(180, 450),
                Overlap = random.Next(0, 4) * 0.1
            };
            var blocks = GenerateDocument(random, document % 4);
            var fragments = await CollectAsync(blocks, options);
            var canonical = string.Join('\n', blocks.Select(block => block.Text));
            var boundaries = SectionStarts(blocks);
            AssertSlices(blocks, fragments);

            var coveredEnd = 0;
            for (var index = 0; index < fragments.Count; index++)
            {
                var fragment = fragments[index];
                var start = (int)fragment.Location.CharStart;
                var end = (int)fragment.Location.CharEnd;
                var overlapLength = Math.Max(0, coveredEnd - start);
                var overlapWords = CountFixtureWords(canonical[start..(start + overlapLength)]);

                Assert.Equal(DocumentId, fragment.DocumentId);
                Assert.Equal(index, fragment.FragmentId);
                Assert.Equal(index == 0 ? null : index - 1, fragment.PrevId);
                Assert.Equal(index + 1 == fragments.Count ? null : index + 1, fragment.NextId);
                Assert.True(end > coveredEnd, $"Document {document}, fragment {index} made no progress.");
                Assert.True(start <= coveredEnd || canonical.AsSpan(coveredEnd, start - coveredEnd).Trim().IsEmpty,
                    $"Document {document}, fragment {index} skips non-whitespace text.");
                Assert.InRange(fragment.Text.Length, 1, options.MaxChars);
                Assert.InRange(fragment.WordCount, 0, options.MaxWords);
                Assert.Equal(CountFixtureWords(fragment.Text), fragment.WordCount);
                Assert.True(!char.IsHighSurrogate(fragment.Text[^1]) && !char.IsLowSurrogate(fragment.Text[0]));
                Assert.True(overlapWords <= Math.Ceiling(2 * options.Overlap * options.TargetWords));
                Assert.True(2 * overlapWords <= fragment.WordCount);
                if (overlapLength > 0)
                {
                    Assert.True(overlapWords > 0);
                    Assert.DoesNotContain(boundaries, boundary => boundary > start && boundary <= coveredEnd);
                }

                if (index + 1 < fragments.Count && fragment.WordCount is > 0 && fragment.WordCount < options.MinWords)
                {
                    var next = fragments[index + 1];
                    var nextSection = boundaries.Any(boundary => boundary >= end && boundary <= next.Location.CharStart);
                    Assert.True(nextSection || 2 * overlapWords < fragment.WordCount,
                        $"Document {document}, fragment {index} contains too little new text.");
                }

                coveredEnd = end;
            }

            Assert.True(canonical.AsSpan(coveredEnd).Trim().IsEmpty, $"Document {document} lost its final text.");
        }
    }

    private static Block[] GenerateDocument(Random random, int shape)
    {
        var inputs = new List<BlockInput>();
        var chapters = random.Next(1, 5);
        for (var chapter = 0; chapter < chapters; chapter++)
        {
            var chapterName = $"Chapter {chapter}";
            if (shape == 3 && chapter == 0)
            {
                inputs.Add(new("Title", new([]), 1));
            }

            string[] chapterPath = shape switch
            {
                0 => [],
                3 => ["Title", chapterName],
                _ => [chapterName]
            };
            if (shape >= 2)
            {
                inputs.Add(new(chapterName, new(shape == 3 ? ["Title"] : []), 2));
            }

            AddBody(chapterPath);
            if (shape >= 2)
            {
                var sectionCount = random.Next(1, 4);
                for (var section = 0; section < sectionCount; section++)
                {
                    var sectionName = $"Section {section}";
                    inputs.Add(new(sectionName, new([.. chapterPath]), 3));
                    AddBody([.. chapterPath, sectionName]);
                }
            }
        }

        return MakeBlocks([.. inputs]);

        void AddBody(string[] path)
        {
            var blockCount = random.Next(1, 8);
            for (var index = 0; index < blockCount; index++)
            {
                var text = random.Next(index == 0 ? 4 : 7) switch
                {
                    0 => Words(random.Next(1, 52)) + ".",
                    1 => $"{Words(random.Next(1, 40))}! {Words(random.Next(1, 58))}? {Words(random.Next(1, 14))}.",
                    2 => Words(random.Next(50, 160)),
                    3 => "x" + string.Concat(Enumerable.Repeat("𐐀x", random.Next(60, 200))),
                    4 => "— | —\n---",
                    5 => " \t\n",
                    _ => string.Empty
                };
                inputs.Add(new(text, new([.. path])));
            }
        }
    }

    private static List<long> SectionStarts(Block[] blocks)
    {
        var result = new List<long>();
        ImmutableArray<string> previous = [];
        foreach (var block in blocks)
        {
            var path = block.SectionPath.Headings;
            if (block.Kind == BlockKind.Heading || !path.AsSpan().SequenceEqual(previous.AsSpan()))
            {
                result.Add(block.Location.CharStart);
            }

            previous = block.Kind == BlockKind.Heading ? path.Add(block.Text) : path;
        }

        return result;
    }

    private static int CountFixtureWords(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Count(token => token.EnumerateRunes().Any(System.Text.Rune.IsLetterOrDigit));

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
        await foreach (var block in Generate(13))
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


    private static void AssertSlices(string repeatedBlock, Fragment fragment)
    {
        var remaining = fragment.Text.AsSpan();
        var start = (int)(fragment.Location.CharStart % (repeatedBlock.Length + 1));
        while (!remaining.IsEmpty)
        {
            if (start == repeatedBlock.Length)
            {
                Assert.Equal('\n', remaining[0]);
                remaining = remaining[1..];
                start = 0;
                continue;
            }

            var length = Math.Min(remaining.Length, repeatedBlock.Length - start);
            Assert.True(remaining[..length].SequenceEqual(repeatedBlock.AsSpan(start, length)));
            remaining = remaining[length..];
            start += length;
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

