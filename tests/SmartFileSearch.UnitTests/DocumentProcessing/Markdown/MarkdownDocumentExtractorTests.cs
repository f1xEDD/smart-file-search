using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Options;
using SmartFileSearch.DocumentProcessing.Fragmentation;
using SmartFileSearch.DocumentProcessing.Markdown;
using Xunit;

namespace SmartFileSearch.UnitTests.DocumentProcessing.Markdown;

public sealed class MarkdownDocumentExtractorTests
{
    [Fact]
    [Trait("AC", "AC-09")]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_ControlCharacters_RemovesNulBeforeMarkdigCanReplaceIt()
    {
        var block = Assert.Single(await ReadAsync("left\0right\u0085\u0005\rnext\tline\u00ad\u2011end"));
        Assert.Equal("leftright\nnext line-end", block.Text);
        Assert.Equal((1, 2), (block.Location.LineStart, block.Location.LineEnd));
        ExtractionTestSource.AssertCanonical([block]);
    }

    [Fact]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_MultilineInlineCodeInQuote_PreservesBreakWithoutQuoteMarkup()
    {
        var blocks = await ReadAsync("> before `` alpha\n> beta `` after");
        var block = Assert.Single(blocks);
        Assert.Equal("before alpha\nbeta after", block.Text);
        Assert.Equal((1, 2), (block.Location.LineStart, block.Location.LineEnd));
    }

    [Fact]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_PipeTableWithoutOuterPipes_PreservesCellsOrderAndLines()
    {
        var blocks = await ReadAsync("x | y\n--|--\n1 | 2\n\npara");

        Assert.Equal([
            (BlockKind.TableRow, "x | y", 1, 1),
            (BlockKind.TableRow, "1 | 2", 3, 3),
            (BlockKind.Paragraph, "para", 5, 5)
        ], blocks.Select(block => (block.Kind, block.Text, block.Location.LineStart!.Value, block.Location.LineEnd!.Value)));
        ExtractionTestSource.AssertCanonical(blocks);
    }

    [Fact]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_FenceInsideListItem_RemovesContainerIndentationAndKeepsCodeIndentation()
    {
        const string source = "- before\n\n  ```txt\n  first\n    indented\n  ```\n\n  after";
        var blocks = await ReadAsync(source);

        Assert.Equal([
            (BlockKind.ListItem, "before", 1, 1),
            (BlockKind.CodeBlock, "first\n  indented", 4, 5),
            (BlockKind.ListItem, "after", 8, 8)
        ], blocks.Select(block => (block.Kind, block.Text, block.Location.LineStart!.Value, block.Location.LineEnd!.Value)));
        ExtractionTestSource.AssertCanonical(blocks);
    }

    [Theory]
    [InlineData("1.1 Root", true)]
    [InlineData("1.1. Root", true)]
    [InlineData("2. Root", true)]
    [InlineData("А.1 Root", true)]
    [InlineData("2024 highlights", false)]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_NumberedAndUnnumberedHeadings_UsesNearestNumberedAncestorOrRoot(
        string title, bool numbered)
    {
        var blocks = await ReadAsync($"# Glossary\n## {title}\n### Appendix\n#### А.1 Nested\n\nBody");

        string[][] expected = numbered
            ? [[], [], [title], [title], [title, "А.1 Nested"]]
            : [[], ["Glossary"], ["Glossary", title], [], ["А.1 Nested"]];
        Assert.Equal(expected,
            blocks.Select(block => block.SectionPath.Headings.ToArray()));
        ExtractionTestSource.AssertCanonical(blocks);
    }

    [Fact]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_HtmlBlock_DecodesEntitiesAndShiftsRangeForTrimmedSourceLines()
    {
        const string source = "<div>&#13;\nSalt &amp; copper &lt; alloy\n&#13;</div>\n\nAfter";
        var blocks = await ReadAsync(source);

        Assert.Equal([("Salt & copper < alloy", 2, 2), ("After", 5, 5)],
            blocks.Select(block => (block.Text, block.Location.LineStart!.Value, block.Location.LineEnd!.Value)));
        ExtractionTestSource.AssertCanonical(blocks);
    }

    [Fact]
    [Trait("AC", "AC-09")]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_HeadingsQuotesAndInlineMarkup_ProducesCleanTextAndPaths()
    {
        const string markdown = """
            ---
            title: secret yaml
            ---
            # Atlas

            > **bold** and *italic* [label](https://example.invalid/link)
            > ![lens cap](photo.png) `A-12` <https://example.invalid/a> &amp; quartz-
            > second line  
            > third line

            Setext chapter
            --------------

            <div title="a > b">illustration <b>summary</b></div>

            ***

            <!-- nothing to index -->
            """;
        var blocks = await ReadAsync(markdown);
        Assert.Equal(4, blocks.Length);
        Assert.Equal((BlockKind.Heading, "Atlas", 1), (blocks[0].Kind, blocks[0].Text, blocks[0].HeadingLevel));
        Assert.Empty(blocks[0].SectionPath.Headings);
        Assert.Equal("bold and italic label\nlens cap A-12 https://example.invalid/a & quartz-\nsecond line\nthird line", blocks[1].Text);
        Assert.Equal(["Atlas"], blocks[1].SectionPath.Headings);
        Assert.Equal((6, 9), (blocks[1].Location.LineStart, blocks[1].Location.LineEnd));
        Assert.Equal((BlockKind.Heading, "Setext chapter", 2), (blocks[2].Kind, blocks[2].Text, blocks[2].HeadingLevel));
        Assert.Equal(["Atlas"], blocks[2].SectionPath.Headings);
        Assert.Equal("illustration summary", blocks[3].Text);
        Assert.Equal(["Atlas", "Setext chapter"], blocks[3].SectionPath.Headings);
        Assert.All(blocks, block => Assert.Null(block.Location.ParagraphIndex));
        ExtractionTestSource.AssertCanonical(blocks);
    }

    [Fact]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_FencesIndentedCodeNestedListsAndTable_RetainsOrderAndSourceLines()
    {
        const string markdown = """
            ---
            key: ignore
            ---
            Initial paragraph.

            ~~~cs
            int x = 2;
            ~~~

            After fence.

            - parent item
              continuation
              - nested item
            - last item

            | Head A | Head B |
            | --- | --- |
            | cell A | **cell B** |

                echo literal _asterisk_
            """;
        var blocks = await ReadAsync(markdown);
        Assert.Equal([
            (BlockKind.Paragraph, "Initial paragraph.", 4, 4),
            (BlockKind.CodeBlock, "int x = 2;", 7, 7),
            (BlockKind.Paragraph, "After fence.", 10, 10),
            (BlockKind.ListItem, "parent item\ncontinuation", 12, 13),
            (BlockKind.ListItem, "nested item", 14, 14),
            (BlockKind.ListItem, "last item", 15, 15),
            (BlockKind.TableRow, "Head A | Head B", 17, 17),
            (BlockKind.TableRow, "cell A | cell B", 19, 19),
            (BlockKind.CodeBlock, "echo literal _asterisk_", 21, 21)
        ], blocks.Select(block => (block.Kind, block.Text, block.Location.LineStart!.Value, block.Location.LineEnd!.Value)));
        ExtractionTestSource.AssertCanonical(blocks);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("<div>\n", "\n</div>")]
    [Trait("AC", "AC-09")]
    [Trait("AC", "AC-10")]
    public async Task FragmentAsync_LongParagraphOrHtmlBlock_RecountsSourceLinesFromCanonicalOffsets(
        string prefix, string suffix)
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".md");
        var token = TestContext.Current.CancellationToken;
        string paragraph = string.Join('\n', Enumerable.Range(1, 150).Select(i => $"measurement {i:D3} recorded by observer"));
        await File.WriteAllTextAsync(path, $"---\nvariable: secret\n---\n\n{prefix}{paragraph}{suffix}", token);
        int firstLine = 5 + prefix.AsSpan().Count('\n');
        await using var document = await new MarkdownDocumentExtractor().ExtractAsync(path, null, token);
        var options = new ChunkingOptions { TargetWords = 50, MaxWords = 60, MinWords = 25, MaxChars = 450, Overlap = 0 };
        int count = 0;
        await foreach (var fragment in new HierarchicalFragmenter().FragmentAsync(Guid.NewGuid(),
                           document.ReadBlocksAsync(token), options, token))
        {
            count++;
            int start = (int)fragment.Location.CharStart;
            int end = (int)fragment.Location.CharEnd;
            Assert.Equal(paragraph[start..end], fragment.Text);
            Assert.Equal(firstLine + paragraph.AsSpan(0, start).Count('\n'), fragment.Location.LineStart);
            Assert.Equal(firstLine + paragraph.AsSpan(0, end - (fragment.Text.EndsWith('\n') ? 1 : 0)).Count('\n'),
                fragment.Location.LineEnd);
        }

        Assert.True(count > 2);
    }

    [Theory]
    [InlineData("")]
    [InlineData("# Previous\n\nEarlier text.\n\n")]
    [Trait("AC", "AC-09")]
    [Trait("AC", "AC-10")]
    public async Task FragmentAsync_HeadingDirectlyBeforeDeeperNumberedRoot_KeepsLeadingHeadingAndRootPath(string prefix)
    {
        var blocks = await ReadAsync(prefix + "# Manual\n## 1 Intro\n\nStart here.\n\n## 2 Checklist\n\nCheck the seal.");
        string canonical = ExtractionTestSource.AssertCanonical(blocks);
        var token = TestContext.Current.CancellationToken;
        var fragments = await new HierarchicalFragmenter().FragmentAsync(Guid.NewGuid(),
            blocks.ToAsyncEnumerable(), new ChunkingOptions(), token).ToArrayAsync(token);

        Assert.Equal(prefix.Length == 0 ? 2 : 3, fragments.Length);
        var intro = fragments[^2];
        var start = (int)intro.Location.CharStart;
        var end = (int)intro.Location.CharEnd;
        Assert.Equal("Manual\n1 Intro\nStart here.", intro.Text);
        Assert.Equal(canonical[start..end], intro.Text);
        Assert.Equal(prefix.Length == 0 ? 0 : "Previous\nEarlier text.\n".Length, start);
        Assert.Equal("Manual\n1 Intro", intro.HeadingText);
        Assert.Equal(["1 Intro"], intro.SectionPath.Headings);
        int firstLine = 1 + prefix.AsSpan().Count('\n');
        Assert.Equal((firstLine, firstLine + 3), (intro.Location.LineStart, intro.Location.LineEnd));
        Assert.Equal("2 Checklist", fragments[^1].HeadingText);
    }

    private static async Task<Block[]> ReadAsync(string markdown)
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".md");
        await File.WriteAllTextAsync(path, markdown, TestContext.Current.CancellationToken);
        return await ExtractionTestSource.ReadAsync(new MarkdownDocumentExtractor(), path, TestContext.Current.CancellationToken);
    }
}
