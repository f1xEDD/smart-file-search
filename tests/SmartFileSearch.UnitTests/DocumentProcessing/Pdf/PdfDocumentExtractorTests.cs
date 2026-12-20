using AwesomeAssertions;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.DocumentProcessing.Fragmentation;
using SmartFileSearch.DocumentProcessing.Pdf;
using SmartFileSearch.TestFixtures;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Outline;
using UglyToad.PdfPig.Outline.Destinations;
using Xunit;

namespace SmartFileSearch.UnitTests.DocumentProcessing.Pdf;

public sealed class PdfDocumentExtractorTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("AC", "AC-01")]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_BilingualPages_ReportsMetadataCanonicalOffsetsAndPhysicalLocations()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            builder.DocumentInformation.Title = "Payment manual";
            builder.DocumentInformation.Author = "Test Author";
            builder.DocumentInformation.CreationDate = "D:20261210120000+03'00'";
            builder.DocumentInformation.ModifiedDate = "D:20261210140000Z";
            var font = PdfFixture.CyrillicFont(builder);
            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "Порядок оплаты", 770, size: 20);
            PdfFixture.AddLine(page, font, "Срок платежа   указан в договоре.", 738);
            PdfFixture.AddLine(page, font, "Payment terms appear below.", 723);
            page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "Возврат средств занимает три рабочих дня.", 740);
        });
        var progress = new RecordingProgress();
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, progress, CancellationToken);
        document.Metadata.Should().Be(new DocumentMetadata("Payment manual", "Test Author",
            new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.FromHours(3)),
            new DateTimeOffset(2026, 12, 10, 14, 0, 0, TimeSpan.Zero), 2));
        progress.Updates.Should().BeEmpty();

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        string canonical = string.Join('\n', blocks.Select(block => block.Text));
        canonical.Should().Be("Порядок оплаты\nСрок платежа указан в договоре. Payment terms appear below.\nВозврат средств занимает три рабочих дня.");
        long expectedStart = 0;
        foreach (Block block in blocks)
        {
            var location = block.Location;
            location.CharStart.Should().Be(expectedStart);
            (location.CharEnd - location.CharStart).Should().Be(block.Text.Length);
            canonical[(int)location.CharStart..(int)location.CharEnd].Should().Be(block.Text);
            location.PageEnd.Should().Be(location.PageStart);
            location.LineStart.Should().BeNull();
            location.LineEnd.Should().BeNull();
            location.Regions.Should().NotBeEmpty().And.OnlyContain(region => region.PageNumber == location.PageStart &&
                region.Left < region.Right && region.Bottom < region.Top);
            expectedStart = location.CharEnd + 1;
        }

        blocks.Select(block => block.Location.PageStart).Should().Equal(1, 1, 2);
        blocks[1].Location.Regions.Should().HaveCount(2).And.BeInDescendingOrder(region => region.Top);
        blocks[1].Location.Regions[0].Left.Should().BeApproximately(48, 2);
        progress.Updates.Should().Equal(new IndexingProgress(IndexingStage.Extracting, 1, 2),
            new IndexingProgress(IndexingStage.Extracting, 2, 2));
        document.Warnings.Should().BeEmpty();
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_TwoColumnsDrawnInReverseOrder_ReadsLeftColumnBeforeRight()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "RIGHT one with several words of prose.", 760, x: 325);
            PdfFixture.AddLine(page, font, "RIGHT two is part of the first paragraph.", 745, x: 325);
            PdfFixture.AddLine(page, font, "RIGHT three ends the first paragraph now.", 730, x: 325);
            PdfFixture.AddLine(page, font, "RIGHT four starts another paragraph.", 680, x: 325);
            PdfFixture.AddLine(page, font, "LEFT one with several words of prose.", 760);
            PdfFixture.AddLine(page, font, "LEFT two is part of the first paragraph.", 745);
            PdfFixture.AddLine(page, font, "LEFT three ends the first paragraph now.", 730);
            PdfFixture.AddLine(page, font, "LEFT four starts another paragraph.", 680);
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Select(block => block.Kind).Should().OnlyContain(kind => kind == BlockKind.Paragraph);
        string.Join(' ', blocks.Select(block => block.Text)).Should().Be(
            "LEFT one with several words of prose. LEFT two is part of the first paragraph. " +
            "LEFT three ends the first paragraph now. LEFT four starts another paragraph. " +
            "RIGHT one with several words of prose. RIGHT two is part of the first paragraph. " +
            "RIGHT three ends the first paragraph now. RIGHT four starts another paragraph.");
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_HyphensInAndAtEndOfLines_RemovesDiscretionaryHyphens()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.CyrillicFont(builder);
            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "Срок плате-", 750);
            PdfFixture.AddLine(page, font, "жа и проверка ре\u00ADестра-", 735);
            PdfFixture.AddLine(page, font, "Секция бизнес-планов начинается ниже.", 720);
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Should().ContainSingle().Which.Text.Should().Be(
            "Срок платежа и проверка реестра-Секция бизнес-планов начинается ниже.");
        blocks[0].Location.Regions.Should().HaveCount(3);
    }

    [Theory]
    [InlineData("ERR-", "1024", "ERR-1024")]
    [InlineData("KEY-", "code", "KEY-code")]
    [InlineData("Wi-", "Fi", "Wi-Fi")]
    [InlineData("A-", "12/3", "A-12/3")]
    [InlineData("из-", "за", "из-за")]
    [InlineData("кое-", "что", "кое-что")]
    [InlineData("по-", "русски", "по-русски")]
    [InlineData("кто-", "то", "кто-то")]
    [InlineData("что-", "либо", "что-либо")]
    [InlineData("куда-", "нибудь", "куда-нибудь")]
    [InlineData("ну-", "ка", "ну-ка")]
    [InlineData("всё-", "таки", "всё-таки")]
    [InlineData("плате-", "жа", "платежа")]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_HardHyphenAtLineBreak_AppliesIdentifierAndRussianRules(
        string before, string after, string expected)
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.CyrillicFont(builder);
            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, $"Проверяем перенос слова {before}", 750);
            PdfFixture.AddLine(page, font, $"{after} внутри одного абзаца.", 735);
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Should().ContainSingle().Which.Text.Should().Be($"Проверяем перенос слова {expected} внутри одного абзаца.");
    }

    [Theory]
    [InlineData("плате-", "жа", "платежа")]
    [InlineData("ERR-", "1024", "ERR-1024")]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_WordSplitAcrossPages_JoinsTextAndRetainsBothPageRegions(
        string before, string after, string expected)
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.CyrillicFont(builder);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, $"Указан номер {before}", 750);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, $"{after} для проверки записи.", 750);
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        Block block = blocks.Should().ContainSingle().Which;
        block.Text.Should().Be($"Указан номер {expected} для проверки записи.");
        block.Location.PageStart.Should().Be(1);
        block.Location.PageEnd.Should().Be(2);
        block.Location.Regions.Select(region => region.PageNumber).Should().Equal(1, 2);
        block.Location.CharStart.Should().Be(0);
        block.Location.CharEnd.Should().Be(block.Text.Length);
    }

    [Fact]
    [Trait("AC", "AC-02")]
    public async Task ReadBlocksAsync_ParagraphHyphenatedAcrossThreePages_EmitsFinishedTextBeforeFinalPage()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.CyrillicFont(builder);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, "Подтверждение плате-", 715);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, "жа сопровождает прове-", 715);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, "рка условий договора.", 715);
        });
        var progress = new RecordingProgress();
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, progress, CancellationToken);
        await using var blocks = document.ReadBlocksAsync(CancellationToken).GetAsyncEnumerator(CancellationToken);

        (await blocks.MoveNextAsync()).Should().BeTrue();
        blocks.Current.Text.Should().Be("Подтверждение платежа сопровождает");
        blocks.Current.Location.PageStart.Should().Be(1);
        blocks.Current.Location.PageEnd.Should().Be(2);
        long nextStart = blocks.Current.Location.CharEnd + 1;
        progress.Updates.Select(update => update.ProcessedUnits).Should().Equal(1, 2);
        (await blocks.MoveNextAsync()).Should().BeTrue();
        blocks.Current.Text.Should().Be("проверка условий договора.");
        blocks.Current.Location.PageStart.Should().Be(2);
        blocks.Current.Location.PageEnd.Should().Be(3);
        blocks.Current.Location.CharStart.Should().Be(nextStart);
        (await blocks.MoveNextAsync()).Should().BeFalse();
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_FontSizeWithoutBookmarks_RanksHeadingsAndCarriesSectionPathAcrossPages()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "Chapter", 770, size: 22);
            PdfFixture.AddLine(page, font, "First body paragraph contains sufficient text.", 740);
            page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "Details", 695, size: 15);
            page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "Continuation of the section on the next page.", 750);
            PdfFixture.AddLine(page, font, "Other details", 690, size: 15);
            PdfFixture.AddLine(page, font, "Next chapter", 630, size: 22);
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Select(block => block.Kind).Should().Equal(BlockKind.Heading, BlockKind.Paragraph, BlockKind.Heading,
            BlockKind.Paragraph, BlockKind.Heading, BlockKind.Heading);
        blocks.Select(block => block.HeadingLevel).Should().Equal(1, null, 2, null, 2, 1);
        blocks[0].SectionPath.Headings.Should().BeEmpty();
        blocks[1].SectionPath.Headings.Should().Equal("Chapter");
        blocks[2].SectionPath.Headings.Should().Equal("Chapter");
        blocks[2].Location.PageStart.Should().Be(2);
        blocks[3].SectionPath.Headings.Should().Equal("Chapter", "Details");
        blocks[4].SectionPath.Headings.Should().Equal("Chapter");
        blocks[5].SectionPath.Headings.Should().BeEmpty();
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_SameSizeHeadingLinesInOneBlock_EmitsSingleHeading()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "Monthly", 770, size: 20);
            PdfFixture.AddLine(page, font, "Payment Report", 746, size: 20);
            PdfFixture.AddLine(page, font, "Body text explains the changes for all accounts.", 705);
            PdfFixture.AddLine(page, font, "This paragraph provides an overview of the results.", 690);
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        Block heading = blocks.Should().ContainSingle(block => block.Kind == BlockKind.Heading).Which;
        heading.Text.Should().Be("Monthly Payment Report");
        heading.HeadingLevel.Should().Be(1);
        heading.Location.Regions.Should().HaveCount(2);
        blocks[^1].SectionPath.Headings.Should().Equal("Monthly Payment Report");
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_PageMostlySmallTableText_KeepsLargerProseAsParagraph()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "These are the latest monthly totals.", 760);
            for (int row = 0; row < 12; row++)
            {
                PdfFixture.AddLine(page, font, $"Item {row}", 720 - row * 12, size: 8);
                PdfFixture.AddLine(page, font, "Current quarterly balance", 720 - row * 12, x: 180, size: 8);
                PdfFixture.AddLine(page, font, $"{row * 10}", 720 - row * 12, x: 375, size: 8);
            }
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Should().NotContain(block => block.Kind == BlockKind.Heading);
        blocks.Should().ContainSingle(block => block.Kind == BlockKind.Paragraph)
            .Which.Text.Should().Be("These are the latest monthly totals.");
        blocks.Count(block => block.Kind == BlockKind.TableRow).Should().Be(12);
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_TwelveAlignedCyrillicProseLinesPerColumn_KeepsParagraphsInColumnOrder()
    {
        using var fixture = new PdfFixture();
        string[] left = Enumerable.Range(1, 12).Select(index => $"Левая колонка строка {index} слов.").ToArray();
        string[] right = Enumerable.Range(1, 12).Select(index => $"Правая колонка строка {index} слов.").ToArray();
        fixture.Write(builder =>
        {
            var font = PdfFixture.CyrillicFont(builder);
            var page = builder.AddPage(PageSize.A4);
            for (int index = 0; index < left.Length; index++)
            {
                PdfFixture.AddLine(page, font, right[index], 750 - index * 15, x: 325);
                PdfFixture.AddLine(page, font, left[index], 750 - index * 15);
            }
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Should().OnlyContain(block => block.Kind == BlockKind.Paragraph);
        string.Join(' ', blocks.Select(block => block.Text)).Should().Be(string.Join(' ', left.Concat(right)));
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_NestedBookmarksAndUnprintedTitle_UsesOutlineHierarchyAndDestination()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "Chapter", 770);
            PdfFixture.AddLine(page, font, "Introductory paragraph with sufficient text.", 735);
            PdfFixture.AddLine(page, font, "Terms", 700);
            PdfFixture.AddLine(page, font, "Payment information for this subsection.", 665);
            page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "Text above the second page destination.", 750);
            PdfFixture.AddLine(page, font, "Text below the second page destination.", 690);
            builder.Bookmarks = new Bookmarks([
                new DocumentBookmarkNode("Chapter", 0,
                    new ExplicitDestination(1, ExplicitDestinationType.FitPage, ExplicitDestinationCoordinates.Empty), [
                        new DocumentBookmarkNode("Terms", 1,
                            new ExplicitDestination(1, ExplicitDestinationType.FitHorizontally, new(708)), [])
                    ]),
                new DocumentBookmarkNode("Appendix label", 0,
                    new ExplicitDestination(2, ExplicitDestinationType.FitHorizontally, new(710)), [])
            ]);
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Where(block => block.Kind == BlockKind.Heading).Select(block => (block.Text, block.HeadingLevel))
            .Should().Equal(("Chapter", (int?)1), ("Terms", (int?)2));
        blocks.Single(block => block.Text == "Terms").SectionPath.Headings.Should().Equal("Chapter");
        blocks.Single(block => block.Text.StartsWith("Payment", StringComparison.Ordinal))
            .SectionPath.Headings.Should().Equal("Chapter", "Terms");
        blocks.Single(block => block.Text.StartsWith("Text above", StringComparison.Ordinal))
            .SectionPath.Headings.Should().Equal("Chapter", "Terms");
        blocks.Single(block => block.Text.StartsWith("Text below", StringComparison.Ordinal))
            .SectionPath.Headings.Should().Equal("Appendix label");
        blocks.Should().NotContain(block => block.Text == "Appendix label");
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_NumberedBookmarkWithWrappedTitle_MatchesTwoLinesAndFallsBackForUnprintedTitle()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "1) Monthly payment", 770);
            PdfFixture.AddLine(page, font, "terms and conditions", 754);
            PdfFixture.AddLine(page, font, "The terms apply to this payment period.", 719);
            PdfFixture.AddLine(page, font, "This body text lies at the second destination.", 650);
            builder.Bookmarks = new Bookmarks([
                new DocumentBookmarkNode("2.3. Monthly payment terms and conditions", 0,
                    new ExplicitDestination(1, ExplicitDestinationType.FitPage, ExplicitDestinationCoordinates.Empty), []),
                new DocumentBookmarkNode("4. Heading text not printed", 0,
                    new ExplicitDestination(1, ExplicitDestinationType.FitHorizontally, new(670)), [])
            ]);
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        Block heading = blocks.Should().ContainSingle(block => block.Kind == BlockKind.Heading).Which;
        heading.Text.Should().Be("1) Monthly payment terms and conditions");
        heading.Location.Regions.Should().HaveCount(2);
        blocks[1].SectionPath.Headings.Should().Equal("2.3. Monthly payment terms and conditions");
        blocks[2].Text.Should().Be("This body text lies at the second destination.");
        blocks[2].SectionPath.Headings.Should().Equal("4. Heading text not printed");
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_MalformedOutlineNode_StillExtractsTextAndUsesFontHeadings()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "Chapter", 770, size: 20);
            PdfFixture.AddLine(page, font, "This paragraph remains readable after outline failure.", 722);
            builder.Bookmarks = new Bookmarks([
                new DocumentBookmarkNode("Invalid node title", 0,
                    new ExplicitDestination(1, ExplicitDestinationType.FitPage, ExplicitDestinationCoordinates.Empty), [])
            ]);
        });
        byte[] pdf = await File.ReadAllBytesAsync(fixture.Path, CancellationToken);
        int title = pdf.AsSpan().IndexOf("/Title"u8);
        title.Should().BeGreaterThanOrEqualTo(0);
        // Preserve the cross-reference offsets while making the required bookmark title unreadable.
        "/Other"u8.CopyTo(pdf.AsSpan(title));
        await File.WriteAllBytesAsync(fixture.Path, pdf, CancellationToken);
        using (var raw = PdfDocument.Open(pdf))
        {
            Assert.Throws<PdfDocumentFormatException>(() => raw.TryGetBookmarks(out _, allowContainerNode: true));
        }

        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);
        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Select(block => block.Text).Should().Equal("Chapter", "This paragraph remains readable after outline failure.");
        blocks[0].Kind.Should().Be(BlockKind.Heading);
        blocks[1].SectionPath.Headings.Should().Equal("Chapter");
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_ThreeAlignedTableRows_EmitsOneBlockPerRow()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "Table of payment items and their quantities.", 775);
            PdfFixture.AddLine(page, font, "Item", 730);
            PdfFixture.AddLine(page, font, "Quantity", 730, x: 144);
            PdfFixture.AddLine(page, font, "Paper", 715);
            PdfFixture.AddLine(page, font, "10", 715, x: 144);
            PdfFixture.AddLine(page, font, "Electric power", 700);
            PdfFixture.AddLine(page, font, "20", 700, x: 144);
            PdfFixture.AddLine(page, font, "Values apply to the current account only.", 650);
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Select(block => block.Kind).Should().Equal(BlockKind.Paragraph, BlockKind.TableRow, BlockKind.TableRow,
            BlockKind.TableRow, BlockKind.Paragraph);
        blocks.Where(block => block.Kind == BlockKind.TableRow).Select(block => block.Text)
            .Should().Equal("Item | Quantity", "Paper | 10", "Electric power | 20");
        blocks[2].Location.Regions.Should().ContainSingle().Which.Right.Should().BeGreaterThan(145);
    }

    [Fact]
    [Trait("AC", "AC-25")]
    public async Task ReadBlocksAsync_ImagePageWithShortNumber_CompletesWithPageWarning()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, "This first page contains several words.", 750);
            PdfFixture.AddLine(PdfFixture.AddScanPage(builder), font, "17", 30);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, "This third page contains several words.", 750);
        });
        var progress = new RecordingProgress();
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, progress, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Where(block => block.Text.Length >= 20).Select(block => block.Location.PageStart).Should().Equal(1, 3);
        var warning = document.Warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(ExtractionWarningCode.PartiallyScanned);
        warning.Pages.Should().Equal(2);
        progress.Updates.Select(update => update.ProcessedUnits).Should().Equal(1, 2, 3);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    [Trait("AC", "AC-25")]
    public async Task ReadBlocksAsync_AtLeastNinetyPercentScans_ReportsNoTextLayerAfterProgress(int pages)
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            if (pages > 1)
            {
                var font = PdfFixture.LatinFont(builder);
                PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, "The first page has enough text to yield a block.", 715);
                PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, "The second page also has at least twenty characters.", 715);
            }

            for (int index = pages > 1 ? 2 : 0; index < pages; index++)
            {
                PdfFixture.AddScanPage(builder);
            }
        });
        var progress = new RecordingProgress();
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, progress, CancellationToken);
        await using var blocks = document.ReadBlocksAsync(CancellationToken).GetAsyncEnumerator(CancellationToken);
        if (pages == 20)
        {
            (await blocks.MoveNextAsync()).Should().BeTrue();
            blocks.Current.Location.PageStart.Should().Be(1);
            progress.Updates.Should().ContainSingle();
        }

        var error = await Assert.ThrowsAsync<DocumentProcessingException>(async () =>
        {
            while (await blocks.MoveNextAsync())
            {
            }
        });

        error.Code.Should().Be(DocumentErrorCode.NoTextLayer);
        document.IsCompleted.Should().BeFalse();
        progress.Updates.Select(update => update.ProcessedUnits).Should().Equal(Enumerable.Range(1, pages).Select(page => (long)page));
    }

    [Fact]
    [Trait("AC", "AC-25")]
    public async Task ReadBlocksAsync_OneTextPageAndEightScans_ReportsAllScansIncludingShortLabels()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, "The first page contains readable body text.", 750);
            for (int page = 2; page <= 9; page++)
            {
                var scan = PdfFixture.AddScanPage(builder);
                if (page == 7)
                {
                    PdfFixture.AddLine(scan, font, "Page 7", 32);
                }
            }
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks[0].Text.Should().Be("The first page contains readable body text.");
        ExtractionWarning warning = document.Warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(ExtractionWarningCode.PartiallyScanned);
        warning.Pages.Should().Equal(Enumerable.Range(2, 8));
    }

    [Fact]
    [Trait("AC", "AC-25")]
    public async Task ReadBlocksAsync_BlankPageBetweenTextPages_OmitsBlankWithoutScanWarning()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, "This is the first readable body paragraph.", 750);
            builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, "This is the third page with body text.", 750);
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Select(block => block.Location.PageStart).Should().Equal(1, 3);
        document.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-25")]
    public async Task ReadBlocksAsync_BlankOrVectorOnlyPage_FailsWithEmptyDocument(bool drawRectangle)
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var page = builder.AddPage(PageSize.A4);
            if (drawRectangle)
            {
                page.DrawRectangle(new PdfPoint(48, 48), 80, 120, 1);
            }
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);
        await using var blocks = document.ReadBlocksAsync(CancellationToken).GetAsyncEnumerator(CancellationToken);

        var error = await Assert.ThrowsAsync<DocumentProcessingException>(async () => await blocks.MoveNextAsync());

        error.Code.Should().Be(DocumentErrorCode.EmptyDocument);
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_TwoThousandBlankPages_StreamsToEmptyDocument()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            for (int page = 0; page < 2000; page++)
            {
                builder.AddPage(PageSize.A4);
            }
        });
        var progress = new RecordingProgress();
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, progress, CancellationToken);
        await using var blocks = document.ReadBlocksAsync(CancellationToken).GetAsyncEnumerator(CancellationToken);

        var error = await Assert.ThrowsAsync<DocumentProcessingException>(async () => await blocks.MoveNextAsync());

        Assert.Equal(DocumentErrorCode.EmptyDocument, error.Code);
        Assert.Equal(2000, document.Metadata.PageCount);
        Assert.Equal(2000, progress.Updates[^1].ProcessedUnits);
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ExtractAsync_TruncatedPdf_ReportsCorruptedDocument()
    {
        using var fixture = CreateTextPages(1);
        await using (var file = File.OpenWrite(fixture.Path))
        {
            file.SetLength(45);
        }

        var error = await Assert.ThrowsAsync<DocumentProcessingException>(() =>
            new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken));

        error.Code.Should().Be(DocumentErrorCode.CorruptedDocument);
        File.Delete(fixture.Path);
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ExtractAsync_UserPasswordRequired_ReportsPasswordProtected()
    {
        // A PdfPig-generated page was encrypted with pypdf; extraction needs no test-time tooling.
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "pdf", "password-protected.pdf");

        var error = await Assert.ThrowsAsync<DocumentProcessingException>(() =>
            new PdfDocumentExtractor().ExtractAsync(path, null, CancellationToken));

        error.Code.Should().Be(DocumentErrorCode.PasswordProtected);
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_OwnerPasswordOnly_ExtractsWithoutPassword()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "pdf", "owner-encrypted.pdf");
        await using var document = await new PdfDocumentExtractor().ExtractAsync(path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Select(block => block.Text).Should().Equal("Порядок оплаты",
            "Срок платежа указан в договоре. Payment terms appear below.");
        document.Metadata.PageCount.Should().Be(1);
        document.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("AC", "AC-01")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2201:Do not raise reserved exception types",
        Justification = "The layout seam must simulate an unexpected NullReferenceException from PdfPig.")]
    public async Task ReadBlocksAsync_LayoutFailsOnSecondPage_ClassifiesFailureAndDisposesFile(bool unexpected)
    {
        using var fixture = CreateTextPages(3);
        Exception injected = unexpected ? new NullReferenceException("Synthetic layout failure") :
            new DocumentProcessingException(DocumentErrorCode.EmptyDocument, "Synthetic classified layout failure");
        var extractor = new PdfDocumentExtractor(readLayout: (page, letters, token) => page.Number == 2
            ? throw injected : PdfPageLayout.ReadLines(page, letters, token));
        var progress = new RecordingProgress();
        await using (var document = await extractor.ExtractAsync(fixture.Path, progress, CancellationToken))
        {
            await using var blocks = document.ReadBlocksAsync(CancellationToken).GetAsyncEnumerator(CancellationToken);
            (await blocks.MoveNextAsync()).Should().BeTrue();
            blocks.Current.Location.PageStart.Should().Be(1);

            var error = await Assert.ThrowsAsync<DocumentProcessingException>(async () => await blocks.MoveNextAsync());

            if (unexpected)
            {
                error.Code.Should().Be(DocumentErrorCode.CorruptedDocument);
                error.InnerException.Should().BeSameAs(injected);
            }
            else
            {
                error.Should().BeSameAs(injected);
            }

            document.IsCompleted.Should().BeFalse();
            progress.Updates.Select(update => update.ProcessedUnits).Should().Equal(1);
        }

        File.Delete(fixture.Path);
        File.Exists(fixture.Path).Should().BeFalse();
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public void HasFiniteCoordinates_LetterWithNonFiniteBaselineOrBounds_RejectsOnlyMalformedGeometry()
    {
        using var fixture = CreateTextPages(1);
        using var raw = PdfDocument.Open(fixture.Path);
        Letter valid = raw.GetPage(1).Letters[0];
        var invalidBaseline = CopyLetter(new PdfPoint(double.PositiveInfinity, valid.StartBaseLine.Y), valid.BoundingBox);
        var invalidBounds = CopyLetter(valid.StartBaseLine, new PdfRectangle(0, 0, double.NaN, 10));

        PdfPageLayout.HasFiniteCoordinates(valid).Should().BeTrue();
        PdfPageLayout.HasFiniteCoordinates(invalidBaseline).Should().BeFalse();
        PdfPageLayout.HasFiniteCoordinates(invalidBounds).Should().BeFalse();

        Letter CopyLetter(PdfPoint baseline, PdfRectangle bounds) =>
            new(valid.Value, bounds, valid.GlyphRectangleLoose, baseline, valid.EndBaseLine, valid.Width, valid.FontSize,
                valid.FontDetails, valid.RenderingMode, valid.StrokeColor, valid.FillColor, valid.PointSize, valid.TextSequence);
    }

    [Fact]
    [Trait("AC", "AC-02")]
    public async Task ReadBlocksAsync_CancelAfterFirstPage_StopsBeforeSecondPage()
    {
        using var fixture = CreateTextPages(4);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        var progress = new RecordingProgress();
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, progress, CancellationToken);
        await using var blocks = document.ReadBlocksAsync(CancellationToken).GetAsyncEnumerator(cancellation.Token);
        (await blocks.MoveNextAsync()).Should().BeTrue();
        blocks.Current.Location.PageStart.Should().Be(1);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await blocks.MoveNextAsync());

        progress.Updates.Select(update => update.ProcessedUnits).Should().Equal(1);
        document.IsCompleted.Should().BeFalse();
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task DisposeAsync_OpenedWithoutReading_ReleasesFile()
    {
        using var fixture = CreateTextPages(3);
        await using (var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken))
        {
            document.Metadata.PageCount.Should().Be(3);
            document.IsCompleted.Should().BeFalse();
            if (OperatingSystem.IsWindows())
            {
                Assert.Throws<IOException>(() =>
                {
                    using var exclusive = File.Open(fixture.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                });
            }
        }

        using (var exclusive = File.Open(fixture.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            exclusive.Length.Should().BeGreaterThan(0);
        }
        File.Delete(fixture.Path);

        File.Exists(fixture.Path).Should().BeFalse();
    }

    [Fact]
    [Trait("AC", "AC-02")]
    public async Task ReadBlocksAsync_FileOverSizeThreshold_CompletesWithLargeDocumentWarning()
    {
        using var fixture = CreateTextPages(2);
        const long threshold = 1024;
        long size = new FileInfo(fixture.Path).Length;
        size.Should().BeGreaterThan(threshold);

        await using var document = await new PdfDocumentExtractor(threshold).ExtractAsync(fixture.Path, null, CancellationToken);
        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Select(block => block.Text).Should().Equal("Synthetic text on physical page 1 with several words.",
            "Synthetic text on physical page 2 with several words.");
        var warning = document.Warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(ExtractionWarningCode.LargeDocument);
        warning.Value.Should().Be(size);
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_RecurringHeaderAndPageFooterWithinFivePoints_RemovesEveryOccurrence()
    {
        using var fixture = new PdfFixture();
        string[] body = Enumerable.Range(1, 5).Select(index => $"This is body paragraph {index} with enough text.").ToArray();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            for (int index = 0; index < body.Length; index++)
            {
                var page = builder.AddPage(PageSize.A4);
                PdfFixture.AddLine(page, font, "Confidential account statement", 814 + index);
                PdfFixture.AddLine(page, font, body[index], 715);
                PdfFixture.AddLine(page, font, $"Page {index + 8}", 24 + index);
            }
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Select(block => block.Text).Should().Equal(body);
        blocks.Select(block => block.Location.PageStart).Should().Equal(1, 2, 3, 4, 5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-01")]
    public async Task FragmentAsync_MixedOrientationWithThreeLineHeadersAndDeepFooters_KeepsOnlyUniqueBody(
        bool separateLandscapeMargins)
    {
        using var fixture = new PdfFixture();
        string[] labels = ["Amber", "Bronze", "Copper", "Diamond", "Emerald", "Flint", "Granite", "Jade", "Limestone"];
        string[] body = [.. labels.Select(label => $"{label} samples remained stable during measurement.")];
        fixture.Write(builder =>
        {
            var font = PdfFixture.CyrillicFont(builder);
            for (int index = 0; index < body.Length; index++)
            {
                bool landscape = separateLandscapeMargins ? index is >= 3 and < 6 : index % 2 == 1;
                int width = landscape ? 842 : 595;
                int height = landscape ? 595 : 842;
                var page = builder.AddPage(width, height);
                string edition = separateLandscapeMargins && landscape ? "Landscape" : "Standard";
                PdfFixture.AddLine(page, font, $"{edition} reference manual", height - 44, size: 8);
                PdfFixture.AddLine(page, font, $"{edition} version 18.0", height - 50, x: width - 110, size: 7);
                PdfFixture.AddLine(page, font, $"{edition} controlled copy", height - 56, size: 8);
                PdfFixture.AddLine(page, font, body[index], height - (landscape ? 71 : 88));
                PdfFixture.AddLine(page, font, $"{edition} Lab, 2026 Страница {index + 8}", 63);
            }
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);
        var fragments = new HierarchicalFragmenter().FragmentAsync(Guid.NewGuid(), document.ReadBlocksAsync(CancellationToken),
            new(), CancellationToken);

        List<string> sentences = [];
        await foreach (var fragment in fragments)
        {
            sentences.AddRange(fragment.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }

        sentences.Should().Equal(body);
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_RepeatedContentsPagesAndMixedBody_SkipsContentsAndPreservesOrdinaryDots()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.CyrillicFont(builder);
            string[] titles = ["Main contents", "Workshop contents", "Supplementary contents"];
            foreach (string title in titles)
            {
                var contents = builder.AddPage(PageSize.A4);
                PdfFixture.AddLine(contents, font, title, 810, size: 18);
                PdfFixture.AddLine(contents, font, "1.1 Filling the reservoir ....................... 29", 780);
                PdfFixture.AddLine(contents, font, "1.2 Inspecting the pump …………… 30", 762);
                PdfFixture.AddLine(contents, font, "1.3 Purging the valve ··········· 31", 744);
                PdfFixture.AddLine(contents, font, "See the printed manual for more information.", 620);
            }

            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "The reading was stable ... until noon.", 700);
            PdfFixture.AddLine(page, font, "Sensor output was recorded as ....5", 684);
            PdfFixture.AddLine(page, font, "Old procedure ....................... 42", 668);
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Should().OnlyContain(block => block.Location.PageStart == 4 && block.Kind == BlockKind.Paragraph);
        string.Join(' ', blocks.Select(block => block.Text)).Should()
            .Be("The reading was stable ... until noon. Sensor output was recorded as ....5");
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_ContentsRegionBelowPageThreshold_SkipsRegionOnly()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "Index of legacy procedures", 690);
            PdfFixture.AddLine(page, font, "Filling the reservoir ............ 29", 676);
            PdfFixture.AddLine(page, font, "Inspecting the pump ............. 30", 662);
            PdfFixture.AddLine(page, font, "Purging the valve ............... 31", 648);
            PdfFixture.AddLine(page, font, "See the previous edition for details.", 634);
            PdfFixture.AddLine(page, font, "This manual uses a different pump.", 470);
            PdfFixture.AddLine(page, font, "The inlet is located at the front.", 456);
            PdfFixture.AddLine(page, font, "Close the inlet before maintenance.", 442);
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        string.Join(' ', blocks.Select(block => block.Text)).Should()
            .Be("This manual uses a different pump. The inlet is located at the front. Close the inlet before maintenance.");
    }

    [Theory]
    [InlineData("Front matter", "1.1 Pump maintenance", 1)]
    [InlineData("1 Pump systems", "1.1 Pump maintenance", 2)]
    [InlineData("А.1 Pump systems", "B.2 Pump maintenance", 2)]
    [InlineData("2024 highlights", "1.1. Pump maintenance", 1)]
    [InlineData("1. Pump systems", "2. Pump maintenance", 2)]
    [InlineData("1. Pump systems", "2024 highlights", 3)]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_NumberedBookmarkUnderUnnumberedGroup_ReattachesToNearestNumberedAncestor(
        string rootTitle, string childTitle, int level)
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.CyrillicFont(builder);
            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, rootTitle, 750);
            PdfFixture.AddLine(page, font, "Reference material", 700);
            PdfFixture.AddLine(page, font, childTitle, 650);
            PdfFixture.AddLine(page, font, "Check the rotor before servicing the pump.", 600);
            builder.Bookmarks = new Bookmarks([Bookmark(rootTitle, 0, 750,
                Bookmark("Reference material", 1, 700, Bookmark(childTitle, 2, 650)))]);
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        var heading = blocks.Single(block => block.Text == childTitle);
        heading.Kind.Should().Be(BlockKind.Heading);
        heading.HeadingLevel.Should().Be(level);
        string[] expectedPath = level switch
        {
            1 => [childTitle],
            2 => [rootTitle, childTitle],
            _ => [rootTitle, "Reference material", childTitle]
        };
        blocks.Single(block => block.Text.StartsWith("Check", StringComparison.Ordinal)).SectionPath.Headings
            .Should().Equal(expectedPath);

        static DocumentBookmarkNode Bookmark(string title, int level, double top, params BookmarkNode[] children) =>
            new(title, level, new ExplicitDestination(1, ExplicitDestinationType.FitHorizontally, new(top)), children);
    }

    [Fact]
    [Trait("AC", "AC-01")]
    public async Task ReadBlocksAsync_MarginalTextOutsidePageWindowOrVerticalBand_KeepsOccurrences()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            for (int number = 1; number <= 6; number++)
            {
                var page = builder.AddPage(PageSize.A4);
                PdfFixture.AddLine(page, font, $"This is the readable body of page {number}.", 715);
                if (number is 1 or 4 or 6)
                {
                    PdfFixture.AddLine(page, font, "Irregular top label", 815);
                }

                if (number <= 3)
                {
                    PdfFixture.AddLine(page, font, "Moving bottom label", 10 * number);
                }
            }
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Where(block => block.Text == "Irregular top label").Select(block => block.Location.PageStart)
            .Should().Equal(1, 4, 6);
        blocks.Where(block => block.Text == "Moving bottom label").Select(block => block.Location.PageStart)
            .Should().Equal(1, 2, 3);
    }

    private static PdfFixture CreateTextPages(int count)
    {
        var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            for (int page = 1; page <= count; page++)
            {
                PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, $"Synthetic text on physical page {page} with several words.", 715);
            }
        });
        return fixture;
    }

    private static async Task<List<Block>> ReadAllAsync(ExtractedDocument document, CancellationToken cancellationToken)
    {
        List<Block> blocks = [];
        await foreach (Block block in document.ReadBlocksAsync(cancellationToken))
        {
            blocks.Add(block);
        }

        return blocks;
    }

    private sealed class RecordingProgress : IProgress<IndexingProgress>
    {
        public List<IndexingProgress> Updates { get; } = [];

        public void Report(IndexingProgress value) => Updates.Add(value);
    }
}
