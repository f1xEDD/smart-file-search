using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Xml.Linq;
using AwesomeAssertions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Office2010.Word.DrawingShape;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Options;
using SmartFileSearch.DocumentProcessing.Docx;
using SmartFileSearch.DocumentProcessing.Fragmentation;
using Xunit;
using WordText = DocumentFormat.OpenXml.Wordprocessing.Text;

namespace SmartFileSearch.UnitTests.DocumentProcessing.Docx;

public sealed class DocxDocumentExtractorTests
{
    [Fact]
    [Trait("AC", "AC-09")]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_LocalizedAndInheritedStyles_UsesEffectiveOutlineAndParentPath()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, main =>
        {
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(
                Style("cover", "Title"), Style("ru", "Заголовок 1"),
                Style("base", "Custom", new StyleParagraphProperties(new OutlineLevel { Val = 4 })),
                Style("inherited", "Custom Derived", new BasedOn { Val = "base" }));
            return new Body(Styled("Cover", "cover"), Styled("Первый", "ru"),
                Styled("Child", "inherited"), Styled("Direct", "inherited", outline: 1), Paragraph("Body."));
        });

        var blocks = await ReadAsync(path);
        Assert.Equal([1, 1, 5, 2, null], blocks.Select(block => block.HeadingLevel));
        Assert.Equal([[], [], ["Первый"], ["Первый"], ["Первый", "Direct"]],
            blocks.Select(block => block.SectionPath.Headings.ToArray()));
        AssertLocations(blocks);
    }

    [Fact]
    public async Task ReadBlocksAsync_MultilevelNumbering_RendersDecimalStartsOverridesAndRestarts()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, main =>
        {
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
                new AbstractNum(
                    Level(0, 2, "%1"),
                    Level(1, 4, "%1.%2."),
                    Level(2, 8, "%3", restart: 0),
                    Level(3, 1, "•", format: NumberFormatValues.Bullet),
                    Level(4, 1, "%5", format: NumberFormatValues.UpperRoman))
                { AbstractNumberId = 10 },
                new NumberingInstance(new AbstractNumId { Val = 10 }) { NumberID = 1 },
                new NumberingInstance(new AbstractNumId { Val = 10 },
                    new LevelOverride(new StartOverrideNumberingValue { Val = 7 }) { LevelIndex = 0 })
                { NumberID = 2 });
            return new Body(List("Alpha", 1, 0, heading: true), List("First", 1, 1), List("Second", 1, 1),
                List("Never reset", 1, 2), List("Beta", 1, 0, heading: true), List("Restarted", 1, 1),
                List("Still running", 1, 2), List("Bullet", 1, 3), List("Roman", 1, 4), List("Override", 2, 0));
        });

        var blocks = await ReadAsync(path);
        Assert.Equal(["2 Alpha", "2.4. First", "2.5. Second", "8 Never reset", "3 Beta", "3.4. Restarted",
            "9 Still running", "Bullet", "Roman", "7 Override"], blocks.Select(block => block.Text));
        Assert.Equal(BlockKind.Heading, blocks[0].Kind);
        Assert.Equal(["2 Alpha"], blocks[1].SectionPath.Headings);
        Assert.Equal(["3 Beta"], blocks[5].SectionPath.Headings);
        Assert.Equal(BlockKind.ListItem, blocks[7].Kind);
        AssertLocations(blocks);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_DirectNumberingOnLinkedHeadings_AdvancesStyleNumberingAndRestartsDeeperLevels(
        bool hasStyleNumbering, bool hasLevelStyleLinks)
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, main =>
        {
            Style HeadingStyle(int depth)
            {
                string id = $"{depth}0";
                if (!hasStyleNumbering) return Style(id, $"heading {depth}");

                var numbering = new NumberingProperties();
                if (!hasLevelStyleLinks) numbering.Append(new NumberingLevelReference { Val = depth - 1 });
                numbering.Append(new NumberingId { Val = 149 });
                return Style(id, $"heading {depth}", new StyleParagraphProperties(numbering));
            }

            var styleLevels = new[] { Level(0, 1, "%1"), Level(1, 1, "%1.%2"), Level(2, 1, "%1.%2.%3"),
                Level(3, 1, "%1.%2.%3.%4") };
            if (hasLevelStyleLinks)
            {
                for (int index = 0; index < styleLevels.Length; index++)
                {
                    styleLevels[index].AddChild(new ParagraphStyleIdInLevel { Val = $"{index + 1}0" });
                }
            }

            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(Enumerable.Range(1, 4).Select(HeadingStyle));
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
                new AbstractNum(styleLevels) { AbstractNumberId = 1 },
                new AbstractNum(Level(0, 1, "%1"), Level(1, 1, "%1.%2")) { AbstractNumberId = 2 },
                new AbstractNum(Level(0, 1, "%1"), Level(1, 1, "%1.%2"), Level(2, 1, "%1.%2.%3"))
                { AbstractNumberId = 3 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 149 },
                new NumberingInstance(new AbstractNumId { Val = 2 }) { NumberID = 4 },
                new NumberingInstance(new AbstractNumId { Val = 3 }) { NumberID = 134 });
            return new Body(Styled("Cover", "10", numberId: 0, level: 0),
                Styled("Section", "20", numberId: 4, level: 1),
                Styled("First topic", "30", numberId: 134, level: 2),
                Styled("Second topic", "30"), Styled("Third topic", "30"), Styled("Detail", "40"),
                Styled("Unnumbered", "30", numberId: 0, level: 2), Styled("Next detail", "40"),
                Styled("Next direct topic", "30", numberId: 134, level: 2), Styled("Restarted detail", "40"),
                Styled("Next section", "20"), Styled("First numbered chapter", "10"));
        });

        var blocks = await ReadAsync(path);
        blocks.Select(block => block.Text).Should().Equal(
            "Cover", "1.1 Section", "1.1.1 First topic", "1.1.2 Second topic", "1.1.3 Third topic",
            "1.1.3.1 Detail", "Unnumbered", "1.1.3.2 Next detail", "1.1.2 Next direct topic",
            "1.1.4.1 Restarted detail", "1.2 Next section", "1 First numbered chapter");
        blocks.Select(block => block.HeadingLevel).Should().Equal(1, 2, 3, 3, 3, 4, 3, 4, 3, 4, 2, 1);
        AssertLocations(blocks);
    }

    [Fact]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_DirectNumberingOnUnlinkedHeading_OnlyAdvancesDirectList()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, main =>
        {
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(Style("unlinked", "heading 1"));
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
                new AbstractNum(Level(0, 1, "%1")) { AbstractNumberId = 1 },
                new AbstractNum(Level(0, 8, "%1")) { AbstractNumberId = 2 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 },
                new NumberingInstance(new AbstractNumId { Val = 2 }) { NumberID = 2 });
            return new Body(Styled("First direct", "unlinked", numberId: 1, level: 0),
                Styled("Plain", "unlinked"), List("Other list", 2, 0),
                Styled("Second direct", "unlinked", numberId: 1, level: 0));
        });

        var blocks = await ReadAsync(path);
        blocks.Select(block => block.Text).Should().Equal("1 First direct", "Plain", "8 Other list", "2 Second direct");
    }

    [Fact]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_DirectNumberIdWithoutLevel_UsesDirectDefaultAndAdvancesLinkedLevel()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, main =>
        {
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(Style("linked", "heading 2"));
            var linkedLevel = Level(1, 1, "%1.%2");
            linkedLevel.AddChild(new ParagraphStyleIdInLevel { Val = "linked" });
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
                new AbstractNum(Level(0, 1, "%1"), linkedLevel) { AbstractNumberId = 1 },
                new AbstractNum(Level(0, 7, "%1")) { AbstractNumberId = 2 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 },
                new NumberingInstance(new AbstractNumId { Val = 2 }) { NumberID = 2 });
            return new Body(Styled("Direct", "linked", numberId: 2), Styled("Style", "linked"));
        });

        var blocks = await ReadAsync(path);
        blocks.Select(block => block.Text).Should().Equal("7 Direct", "1.2 Style");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_DirectAndStyleNumberingUseSameCounter_AdvancesItOnce(int directId)
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, main =>
        {
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(Style("linked", "heading 1",
                new StyleParagraphProperties(new NumberingProperties(new NumberingId { Val = 1 }))));
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
                new AbstractNum(Level(0, 1, "%1")) { AbstractNumberId = 1 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 2 });
            return new Body(Styled("Direct", "linked", numberId: directId, level: 0), Styled("Style", "linked"));
        });

        var blocks = await ReadAsync(path);
        blocks.Select(block => block.Text).Should().Equal("1 Direct", "2 Style");
    }

    [Fact]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_EmptyNumberedHeadingsAndItems_AdvanceWithoutChangingThePath()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, main =>
        {
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(
                Style("numbered", "heading 3", new StyleParagraphProperties(
                    new NumberingProperties(new NumberingLevelReference { Val = 2 }, new NumberingId { Val = 1 }))));
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
                new AbstractNum(Level(0, 1, "%1"), Level(2, 1, "%3")) { AbstractNumberId = 1 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 });
            var sectionBreak = new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "numbered" },
                new SectionProperties()));
            return new Body(Styled("Original", "numbered"), Styled("", "numbered"),
                List(" \u00ad ", 1, 2, heading: true), sectionBreak, Paragraph("Still in the original section"),
                Styled("Following", "numbered"), List("", 1, 0), List("First visible item", 1, 0));
        });

        var blocks = await ReadAsync(path);
        Assert.Equal(["1 Original", "Still in the original section", "5 Following", "2 First visible item"],
            blocks.Select(block => block.Text));
        Assert.Equal([[], ["1 Original"], [], ["5 Following"]], blocks.Select(block => block.SectionPath.Headings.ToArray()));
        Assert.Equal(BlockKind.ListItem, blocks[^1].Kind);
        AssertLocations(blocks);
    }

    [Theory]
    [Trait("AC", "AC-10")]
    [InlineData("", "%1.%2", "1.1 Root")]
    [InlineData("   ", "%1.%2.", "1.1. Root")]
    [InlineData("", "%2.", "1. Root")]
    public async Task ReadBlocksAsync_EmptyLabelAndNumberedSections_BypassesOnlyUnnumberedAncestorsOfNumberedHeadings(
        string label, string rootLabel, string root)
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, main =>
        {
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
                new AbstractNum(Level(0, 1, label), Level(1, 1, rootLabel)) { AbstractNumberId = 1 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 });
            return new Body(List("Glossary", 1, 0, heading: true), List("Root", 1, 1, heading: true),
                Styled("2024 highlights", "custom", 2), Styled("1.1.1. Nested", "custom", 3), Paragraph("Inside"));
        });

        var blocks = await ReadAsync(path);
        Assert.Equal(["Glossary", root, "2024 highlights", "1.1.1. Nested", "Inside"], blocks.Select(block => block.Text));
        Assert.Equal([[], [], [root], [root], [root, "1.1.1. Nested"]],
            blocks.Select(block => block.SectionPath.Headings.ToArray()));
        AssertLocations(blocks);
    }

    [Fact]
    [Trait("AC", "AC-09")]
    [Trait("AC", "AC-10")]
    public async Task FragmentAsync_TitleDirectlyBeforeDeeperNumberedRoot_KeepsTitleAndUsesTrimmedHeadingPath()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, main =>
        {
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
                new AbstractNum(Level(1, 1, "%2.")) { AbstractNumberId = 1 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 });
            return new Body(Styled("  Manual  ", "custom", 0),
                List("  Intro  ", 1, 1, heading: true), Paragraph("Check the seal."));
        });

        var blocks = await ReadAsync(path);
        Assert.Equal(["Manual", "1. Intro", "Check the seal."], blocks.Select(block => block.Text));
        AssertLocations(blocks);
        var token = TestContext.Current.CancellationToken;
        var fragment = Assert.Single(await new HierarchicalFragmenter().FragmentAsync(Guid.NewGuid(),
            blocks.ToAsyncEnumerable(), new ChunkingOptions(), token).ToArrayAsync(token));
        Assert.Equal("Manual\n1. Intro\nCheck the seal.", fragment.Text);
        Assert.Equal("Manual\n1. Intro", fragment.HeadingText);
        Assert.Equal(["1. Intro"], fragment.SectionPath.Headings);
        Assert.Equal(0, fragment.Location.CharStart);
        Assert.Equal(fragment.Text.Length, fragment.Location.CharEnd);
        Assert.Equal(0, fragment.Location.ParagraphIndex);
    }

    [Fact]
    public async Task ReadBlocksAsync_SharedAbstractNumbering_ContinuesUnlessAnInstanceOverridesTheStart()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, main =>
        {
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
                new AbstractNum(Level(0, 1, "%1.")) { AbstractNumberId = 1 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 2 },
                new NumberingInstance(new AbstractNumId { Val = 1 },
                    new LevelOverride(new StartOverrideNumberingValue { Val = 8 }) { LevelIndex = 0 }) { NumberID = 3 });
            return new Body(List("first", 1, 0), List("second", 2, 0), List("restart", 3, 0),
                List("continues first list", 1, 0), List("continues restarted list", 3, 0));
        });

        var blocks = await ReadAsync(path);
        Assert.Equal(["1. first", "2. second", "8. restart", "3. continues first list", "9. continues restarted list"],
            blocks.Select(block => block.Text));
    }

    [Fact]
    public async Task ReadBlocksAsync_DuplicateStyleAndNumberingIds_KeepsFirstDefinition()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, main =>
        {
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(Style("duplicate", "heading 2"),
                Style("duplicate", "TOC 1"));
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
                new AbstractNum(Level(0, 2, "%1")) { AbstractNumberId = 1 },
                new AbstractNum(Level(0, 99, "%1")) { AbstractNumberId = 1 },
                new AbstractNum(Level(0, 50, "%1")) { AbstractNumberId = 2 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 },
                new NumberingInstance(new AbstractNumId { Val = 2 }) { NumberID = 1 });
            return new Body(Styled("Visible heading", "duplicate"), List("Visible item", 1, 0));
        });

        var blocks = await ReadAsync(path);
        Assert.Equal(["Visible heading", "2 Visible item"], blocks.Select(block => block.Text));
        Assert.Equal(2, blocks[0].HeadingLevel);
    }

    [Fact]
    public async Task ReadBlocksAsync_TablesWithNestedRowsAndVerticalMerges_EmitsOnlyOuterRows()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, _ => new Body(new Table(
            new TableRow(new TableCell(new TableCellProperties(new VerticalMerge { Val = MergedCellValues.Restart }),
                Paragraph("first"), Paragraph("second"), new Table(new TableRow(new TableCell(Paragraph("nested A")),
                    new TableCell(Paragraph("nested B"))))), new TableCell(Paragraph("right"))),
            new TableRow(new TableCell(new TableCellProperties(new VerticalMerge()), Paragraph("hidden duplicate")),
                    new TableCell(Paragraph("continued")))), Paragraph("after table")));

        var blocks = await ReadAsync(path);
        Assert.Equal(["first second nested A | nested B | right", " | continued", "after table"],
            blocks.Select(block => block.Text));
        Assert.Equal([BlockKind.TableRow, BlockKind.TableRow, BlockKind.Paragraph], blocks.Select(block => block.Kind));
        AssertLocations(blocks);
    }

    [Fact]
    public async Task ReadBlocksAsync_RunsRevisionsFieldsChoicesAndTextBoxes_EmitsDisplayedTextInOrder()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, _ =>
        {
            var alternate = new AlternateContent(
                new AlternateContentChoice(new Run(new WordText("choice"))) { Requires = "w" },
                new AlternateContentChoice(new Run(new WordText("another choice"))) { Requires = "w" },
                new AlternateContentFallback(new Run(new WordText("fallback"))));
            return new Body(new Paragraph(
                new Run(new WordText("A"), new TabChar(), new WordText("B"), new Break(), new WordText("C"),
                    new CarriageReturn(), new WordText("D"), new NoBreakHyphen(), new SoftHyphen(), new WordText("E ")),
                new InsertedRun(new Run(new WordText("in "))), new MoveToRun(new Run(new WordText("to "))),
                new DeletedRun(new Run(new DeletedText("deleted "))), new MoveFromRun(new Run(new WordText("from "))),
                Field("begin"), new Run(new FieldCode(" PAGE ")), Field("separate"), new Run(new WordText("42 ")),
                Field("end"), alternate, new Run(new Picture(new DocumentFormat.OpenXml.Vml.Shape(
                    new DocumentFormat.OpenXml.Vml.TextBox(new TextBoxContent(Paragraph("box A"), Paragraph("box B")))))),
                new Run(new WordText(" anchor"))),
                Paragraph("following"));
        });

        var blocks = await ReadAsync(path);
        Assert.Equal(["A B C D-E in to 42 choice anchor", "box A", "box B", "following"], blocks.Select(block => block.Text));
        AssertLocations(blocks);
    }

    [Fact]
    public async Task ReadBlocksAsync_NestedFields_EmitsTextOnlyWhenEveryFieldIsInItsResult()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, _ => new Body(new Paragraph(new Run(new WordText("pre ")), Field("begin"),
            new Run(new FieldCode(" IF ")), Field("begin"), new Run(new FieldCode(" MERGEFIELD x ")),
            Field("separate"), new Run(new WordText("INNER")), Field("end"),
            new Run(new WordText("hidden instruction text"), new TabChar()), Field("separate"),
            new Run(new WordText("OUTER")), Field("end"), new Run(new WordText(" post")))));

        var block = Assert.Single(await ReadAsync(path));
        Assert.Equal("pre OUTER post", block.Text);
    }

    [Fact]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_WpsTextBoxWithTableInsideChoiceAndOuterCell_EmitsItsOwnRowsAndParagraphs()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, _ =>
        {
            const string wps = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
            var table = new Table(new TableRow(new TableCell(Paragraph("A")), new TableCell(Paragraph("B"))));
            var shape = new WordprocessingShape(new TextBoxInfo2(new TextBoxContent(Paragraph("Before box table"),
                table, Paragraph("After box table"))));
            var choice = new AlternateContentChoice(new Run(new Drawing(new DocumentFormat.OpenXml.Drawing.Wordprocessing.Inline(
                new DocumentFormat.OpenXml.Drawing.Graphic(new DocumentFormat.OpenXml.Drawing.GraphicData(shape) { Uri = wps })))))
            { Requires = "wps" };
            choice.AddNamespaceDeclaration("wps", wps);
            var anchor = new Paragraph(new Run(new WordText("Anchor")), new AlternateContent(choice,
                new AlternateContentFallback(new Run(new WordText("fallback")))));
            return new Body(new Table(new TableRow(new TableCell(anchor), new TableCell(Paragraph("Outer cell")))),
                Paragraph("After outer table"));
        });

        var blocks = await ReadAsync(path);
        Assert.Equal(["Anchor | Outer cell", "Before box table", "A | B", "After box table", "After outer table"],
            blocks.Select(block => block.Text));
        Assert.Equal([BlockKind.TableRow, BlockKind.Paragraph, BlockKind.TableRow, BlockKind.Paragraph, BlockKind.Paragraph],
            blocks.Select(block => block.Kind));
        AssertLocations(blocks);
    }

    [Fact]
    public async Task ReadBlocksAsync_ThreeTocConstructionsAndPeripheralParts_OmitsTheirText()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, main =>
        {
            main.AddNewPart<HeaderPart>().Header = new Header(Paragraph("header"));
            main.AddNewPart<FooterPart>().Footer = new Footer(Paragraph("footer"));
            main.AddNewPart<FootnotesPart>().Footnotes = new Footnotes(new Footnote(Paragraph("footnote")) { Id = 1 });
            main.AddNewPart<EndnotesPart>().Endnotes = new Endnotes(new Endnote(Paragraph("endnote")) { Id = 1 });
            main.AddNewPart<WordprocessingCommentsPart>().Comments = new Comments(new Comment(Paragraph("comment")) { Id = "1" });
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(Style("contents", "TOC 3"));
            var control = new SdtBlock(new SdtProperties(new SdtContentDocPartObject(
                new DocPartGallery { Val = "Table of Contents" })), new SdtContentBlock(Paragraph("control entry")));
            return new Body(Paragraph("before"), control,
                new Paragraph(Field("begin"), new Run(new FieldCode(" T")), new Run(new FieldCode("OC \\h")),
                    Field("separate"), new Run(new WordText("first TOC entry"))),
                Paragraph("another TOC entry"), new Paragraph(new Run(new WordText("last TOC entry")), Field("end")),
                Styled("styled TOC entry", "contents"), Paragraph("after"));
        });

        var blocks = await ReadAsync(path);
        Assert.Equal(["before", "after"], blocks.Select(block => block.Text));
        AssertLocations(blocks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_TocEndsInsideNumberedHeading_KeepsVisibleTextAndAdvancesCounters(
        bool hasNumberedTocParagraph)
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, main =>
        {
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
                new AbstractNum(Level(0, 1, "%1")) { AbstractNumberId = 1 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 });
            var toc = new Paragraph(Field("begin"), new Run(new FieldCode("TOC")), Field("separate"),
                new Run(new WordText("first entry")));
            var intro = List("Intro", 1, 0, heading: true);
            var introText = intro.GetFirstChild<Run>()!;
            intro.InsertBefore(Field("end"), introText);
            var body = new Body(toc);
            if (hasNumberedTocParagraph)
            {
                body.Append(List("hidden entry", 1, 0, heading: true));
                intro.InsertAfter(new Run(new WordText("last entry")), intro.ParagraphProperties);
            }

            body.Append(intro, Paragraph("Visible body."), List("Next", 1, 0, heading: true));
            return body;
        });

        var blocks = await ReadAsync(path);
        int number = hasNumberedTocParagraph ? 2 : 1;
        Assert.Equal([$"{number} Intro", "Visible body.", $"{number + 1} Next"], blocks.Select(block => block.Text));
        Assert.Equal(BlockKind.Heading, blocks[0].Kind);
        Assert.Equal([$"{number} Intro"], blocks[1].SectionPath.Headings);
        AssertLocations(blocks);
    }

    [Theory]
    [InlineData("corrupt", DocumentErrorCode.CorruptedDocument)]
    [InlineData("missing", DocumentErrorCode.CorruptedDocument)]
    [InlineData("protected", DocumentErrorCode.PasswordProtected)]
    [InlineData("empty", DocumentErrorCode.EmptyDocument)]
    [InlineData("ratio", DocumentErrorCode.CorruptedDocument)]
    public async Task ReadBlocksAsync_InvalidOrEmptyPackage_ClassifiesFailure(string scenario, DocumentErrorCode expected)
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        var token = TestContext.Current.CancellationToken;
        switch (scenario)
        {
            case "missing":
                using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    using var entry = new StreamWriter(zip.CreateEntry("[Content_Types].xml").Open());
                    entry.Write("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>");
                }
                break;
            case "empty":
                Write(path, _ => new Body(Paragraph("  ")));
                break;
            case "protected":
                await File.WriteAllBytesAsync(path, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1], token);
                break;
            case "ratio":
                Write(path, _ => new Body(Paragraph(new string('a', 1 << 20))));
                break;
            default:
                await File.WriteAllBytesAsync(path, "PK\x03\x04 truncated"u8.ToArray(), token);
                break;
        }

        var error = await Assert.ThrowsAsync<DocumentProcessingException>(() => ReadAsync(path));
        Assert.Equal(expected, error.Code);
    }

    [Fact]
    public async Task ReadBlocksAsync_SmallHighlyCompressedPartAndEmptyForm_StillEmitsVisibleText()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, main =>
        {
            using var zeros = new MemoryStream(new byte[8 * 1024]);
            main.AddNewPart<CustomXmlPart>("application/octet-stream").FeedData(zeros);
            return new Body(new Table(Enumerable.Range(0, 3000).Select(_ => new TableRow(new TableCell(new Paragraph())))),
                Paragraph("Form complete"));
        });

        using (var zip = ZipFile.OpenRead(path))
        {
            Assert.Equal(2, zip.Entries.Count(entry => entry.Length > 100 * entry.CompressedLength));
        }

        Assert.Equal("Form complete", Assert.Single(await ReadAsync(path)).Text);
    }

    [Fact]
    public async Task ReadBlocksAsync_DeclaredPartSizeAboveOneGiB_RejectsEvenWithAcceptedRatio()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        var token = TestContext.Current.CancellationToken;
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var entry = zip.CreateEntry("declared-large.xml").Open())
        {
            entry.WriteByte(0);
        }

        byte[] bytes = await File.ReadAllBytesAsync(path, token);
        int centralDirectoryOffset = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(bytes.Length - 6));
        Assert.Equal(0x02014b50, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(centralDirectoryOffset)));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(centralDirectoryOffset + 20), 1 << 24);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(centralDirectoryOffset + 24), (1 << 30) + 1);
        await File.WriteAllBytesAsync(path, bytes, token);

        var error = await Assert.ThrowsAsync<DocumentProcessingException>(() => ReadAsync(path));
        Assert.Equal(DocumentErrorCode.CorruptedDocument, error.Code);
        Assert.Equal("A DOCX part exceeds the expansion limit.", Assert.IsType<InvalidDataException>(error.InnerException).Message);
    }

    [Theory]
    [InlineData("[Content_Types].xml")]
    [InlineData("word/document.xml")]
    [InlineData("word/_rels/document.xml.rels")]
    public async Task ReadBlocksAsync_PackagePartWithDtd_RejectsWithSafeMessage(string partName)
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, _ => new Body(Paragraph("Synthetic document.")));
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            zip.GetEntry(partName)?.Delete();
            using var part = new StreamWriter(zip.CreateEntry(partName).Open());
            part.Write("<!DOCTYPE root [<!ENTITY note 'synthetic-private-marker'>]><root/>");
        }

        var error = await Assert.ThrowsAsync<DocumentProcessingException>(() => ReadAsync(path));
        Assert.Equal(DocumentErrorCode.CorruptedDocument, error.Code);
        Assert.IsAssignableFrom<System.Xml.XmlException>(error.InnerException);
        Assert.DoesNotContain("synthetic-private-marker", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateArchiveAsync_DeclaredTotalExceedsBudget_RejectsBeforeReadingManifest()
    {
        var token = TestContext.Current.CancellationToken;
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "[Content_Types].xml", "unfinished XML");
            string orphan = new(' ', 1024);
            for (int i = 0; i < 16; i++)
            {
                WriteEntry(zip, FormattableString.Invariant($"unused/{i}.xml"), orphan);
            }
        }

        stream.Position = 0;
        var elapsed = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            DocxDocumentExtractor.ValidateArchiveAsync(stream, 8 * 1024, token));

        Assert.Equal("The DOCX package exceeds the total expansion limit.", error.Message);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), $"Archive validation took {elapsed.Elapsed}.");
    }

    [Fact]
    [Trait("AC", "AC-12")]
    public async Task ValidateArchiveAsync_MultipleRelationshipParts_RejectsAggregateOver64MiB()
    {
        var token = TestContext.Current.CancellationToken;
        using var stream = new FileStream(Path.Combine(Path.GetTempPath(), $"sfs-rels-{Guid.NewGuid():N}.zip"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "[Content_Types].xml", "<Types/>");
            var block = new byte[1024 * 1024];
            for (int part = 0; part < 4; part++)
            {
                using var relationships = zip.CreateEntry($"word/_rels/part{part}.xml.rels", CompressionLevel.NoCompression).Open();
                for (int mib = 0; mib < 16; mib++)
                {
                    await relationships.WriteAsync(block, token);
                }
            }
            using var extra = zip.CreateEntry("word/_rels/extra.xml.RELS").Open();
            extra.WriteByte(0);
        }

        stream.Position = 0;
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            DocxDocumentExtractor.ValidateArchiveAsync(stream, 128L * 1024 * 1024, token));
        Assert.Contains("relationship parts exceed the total", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadBlocksAsync_TooManyOrphanEntries_RejectsBeforeReadingManifest()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            WriteEntry(zip, "[Content_Types].xml", "unfinished XML");
            for (int i = 0; i < 10_000; i++)
            {
                zip.CreateEntry(FormattableString.Invariant($"unused/{i}.xml"));
            }
        }

        var error = await Assert.ThrowsAsync<DocumentProcessingException>(() => ReadAsync(path));

        Assert.Equal(DocumentErrorCode.CorruptedDocument, error.Code);
        Assert.Equal("The DOCX package exceeds the entry limit.", Assert.IsType<InvalidDataException>(error.InnerException).Message);
    }

    [Fact]
    public async Task ReadBlocksAsync_UnreferencedXmlParts_ReadsOnlyTheMainDocument()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, _ => new Body(Paragraph("Synthetic document.")));
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var manifest = zip.GetEntry("[Content_Types].xml")!;
            XDocument types;
            using (var part = manifest.Open())
            {
                types = XDocument.Load(part);
            }
            types.Root!.Add(new XElement(types.Root.Name.Namespace + "Override",
                new XAttribute("PartName", "/unused/notes.xml"), new XAttribute("ContentType", "application/xml")));
            manifest.Delete();
            using (var part = zip.CreateEntry("[Content_Types].xml").Open())
            {
                types.Save(part);
            }
            WriteEntry(zip, "unused/notes.xml", "unfinished XML");
        }

        Assert.Equal("Synthetic document.", Assert.Single(await ReadAsync(path)).Text);
    }

    [Fact]
    public async Task ExtractAsync_ProgressThrowsInvalidOperation_PropagatesTheUnexpectedError()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, _ => new Body(Paragraph("Synthetic document.")));
        var failure = new InvalidOperationException("Synthetic progress failure.");

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => new DocxDocumentExtractor().ExtractAsync(
            path, new FailingProgress(failure), TestContext.Current.CancellationToken));

        Assert.Same(failure, actual);
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(exclusive.Length > 0);
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open());
        writer.Write(content);
    }

    private sealed class FailingProgress(Exception failure) : IProgress<IndexingProgress>
    {
        public void Report(IndexingProgress value) => throw failure;
    }

    [Fact]
    public async Task ReadBlocksAsync_ExternalTemplateAndHyperlink_ReturnsOnlyLocalDocumentText()
    {
        using var source = new ExtractionTestSource();
        using var template = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        string templatePath = template.FilePath(".docx");
        Write(templatePath, _ => new Body(Paragraph("Text in external template.")));
        var templateUri = new Uri(templatePath);
        Write(path, main =>
        {
            var settings = main.AddNewPart<DocumentSettingsPart>();
            var relationship = settings.AddExternalRelationship(
                "http://schemas.openxmlformats.org/officeDocument/2006/relationships/attachedTemplate", templateUri);
            settings.Settings = new Settings(new AttachedTemplate { Id = relationship.Id });
            var hyperlink = main.AddHyperlinkRelationship(templateUri, isExternal: true);
            return new Body(new Paragraph(new Hyperlink(new Run(new WordText("Visible text."))) { Id = hyperlink.Id }));
        });

        Assert.Equal("Visible text.", Assert.Single(await ReadAsync(path)).Text);
    }

    [Fact]
    public async Task ReadBlocksAsync_CancelAfterFirstBlock_DisposesPackageAndReleasesFile()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".docx");
        Write(path, _ => new Body(Paragraph("first"), Paragraph("second")));
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using (var document = await new DocxDocumentExtractor().ExtractAsync(path, null, token))
        await using (var blocks = document.ReadBlocksAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token))
        {
            Assert.True(await blocks.MoveNextAsync());
            Assert.Equal("first", blocks.Current.Text);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await blocks.MoveNextAsync());
        }

        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(exclusive.Length > 0);
    }

    private static void Write(string path, Func<MainDocumentPart, Body> create)
    {
        using var package = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = package.AddMainDocumentPart();
        main.Document = new Document(create(main));
    }

    private static Task<Block[]> ReadAsync(string path) =>
        ExtractionTestSource.ReadAsync(new DocxDocumentExtractor(), path, TestContext.Current.CancellationToken);

    private static void AssertLocations(Block[] blocks)
    {
        Assert.Equal(Enumerable.Range(0, blocks.Length), blocks.Select(block => block.Location.ParagraphIndex!.Value));
        Assert.All(blocks, block =>
        {
            Assert.Null(block.Location.LineStart);
            Assert.Null(block.Location.LineEnd);
        });
        ExtractionTestSource.AssertCanonical(blocks);
    }

    private static Style Style(string id, string name, params OpenXmlElement[] properties)
    {
        var style = new Style(new StyleName { Val = name }) { StyleId = id, Type = StyleValues.Paragraph };
        style.Append(properties);
        return style;
    }

    private static Paragraph Styled(string text, string style, int? outline = null, int? numberId = null,
        int? level = null)
    {
        var properties = new ParagraphProperties(new ParagraphStyleId { Val = style });
        if (numberId is { } id)
        {
            var numbering = new NumberingProperties();
            if (level is { } index) numbering.Append(new NumberingLevelReference { Val = index });
            numbering.Append(new NumberingId { Val = id });
            properties.AppendChild(numbering);
        }

        if (outline is { } depth) properties.AppendChild(new OutlineLevel { Val = depth });
        return new Paragraph(properties, new Run(new WordText(text)));
    }

    private static Paragraph Paragraph(string text) => new(new Run(new WordText(text)));

    private static Paragraph List(string text, int id, int level, bool heading = false)
    {
        var properties = new ParagraphProperties(new NumberingProperties(
            new NumberingLevelReference { Val = level }, new NumberingId { Val = id }));
        if (heading) properties.AppendChild(new OutlineLevel { Val = level });
        return new Paragraph(properties, new Run(new WordText(text)));
    }

    private static Level Level(int index, int start, string text, int? restart = null, NumberFormatValues? format = null)
    {
        var level = new Level(new StartNumberingValue { Val = start },
            new NumberingFormat { Val = format ?? NumberFormatValues.Decimal }) { LevelIndex = index };
        if (restart is { } value) level.AppendChild(new LevelRestart { Val = value });
        level.AppendChild(new LevelText { Val = text });
        return level;
    }

    private static Run Field(string value) => new(new FieldChar { FieldCharType = value switch
    {
        "begin" => FieldCharValues.Begin,
        "separate" => FieldCharValues.Separate,
        _ => FieldCharValues.End
    } });
}
