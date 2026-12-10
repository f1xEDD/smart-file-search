using AwesomeAssertions;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.DocumentProcessing.Pdf;
using SmartFileSearch.TestFixtures;
using UglyToad.PdfPig.Content;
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
    public async Task ReadBlocksAsync_HyphensInAndAtEndOfLines_JoinsOnlyLowercaseContinuations()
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
            "Срок платежа и проверка реестра- Секция бизнес-планов начинается ниже.");
        blocks[0].Location.Regions.Should().HaveCount(3);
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
            PdfFixture.AddLine(page, font, "Details", 695, size: 15);
            PdfFixture.AddLine(page, font, "Second body paragraph contains sufficient text.", 668);
            page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "Continuation of the section on the next page.", 750);
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Select(block => block.Kind).Should().Equal(BlockKind.Heading, BlockKind.Paragraph, BlockKind.Heading,
            BlockKind.Paragraph, BlockKind.Paragraph);
        blocks.Select(block => block.HeadingLevel).Should().Equal(1, null, 2, null, null);
        blocks[0].SectionPath.Headings.Should().BeEmpty();
        blocks[1].SectionPath.Headings.Should().Equal("Chapter");
        blocks[2].SectionPath.Headings.Should().Equal("Chapter");
        blocks[3].SectionPath.Headings.Should().Equal("Chapter", "Details");
        blocks[4].SectionPath.Headings.Should().Equal("Chapter", "Details");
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
    public async Task ReadBlocksAsync_TextlessPageAmongTextPages_CompletesWithPageWarning()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, "This first page contains several words.", 750);
            PdfFixture.AddScanPage(builder);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, "This third page contains several words.", 750);
        });
        var progress = new RecordingProgress();
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, progress, CancellationToken);

        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Select(block => block.Location.PageStart).Should().Equal(1, 3);
        var warning = document.Warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(ExtractionWarningCode.PartiallyScanned);
        warning.Pages.Should().Equal(2);
        progress.Updates.Select(update => update.ProcessedUnits).Should().Equal(1, 2, 3);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [Trait("AC", "AC-25")]
    public async Task ReadBlocksAsync_AtLeastNinetyPercentSparsePages_FailsBeforeFirstBlock(int pages)
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            if (pages > 1)
            {
                var font = PdfFixture.LatinFont(builder);
                PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, "The first page has enough text to yield a block.", 750);
            }

            for (int index = pages > 1 ? 1 : 0; index < pages; index++)
            {
                PdfFixture.AddScanPage(builder);
            }
        });
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);
        await using var blocks = document.ReadBlocksAsync(CancellationToken).GetAsyncEnumerator(CancellationToken);

        var error = await Assert.ThrowsAsync<DocumentProcessingException>(async () => await blocks.MoveNextAsync());

        error.Code.Should().Be(DocumentErrorCode.NoTextLayer);
        document.IsCompleted.Should().BeFalse();
    }

    [Fact]
    [Trait("AC", "AC-25")]
    public async Task ReadBlocksAsync_BlankPage_FailsWithEmptyDocument()
    {
        using var fixture = new PdfFixture();
        fixture.Write(builder => builder.AddPage(PageSize.A4));
        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);
        await using var blocks = document.ReadBlocksAsync(CancellationToken).GetAsyncEnumerator(CancellationToken);

        var error = await Assert.ThrowsAsync<DocumentProcessingException>(async () => await blocks.MoveNextAsync());

        error.Code.Should().Be(DocumentErrorCode.EmptyDocument);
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

    [Theory]
    [InlineData("password-protected.pdf")]
    [InlineData("owner-encrypted.pdf")]
    [Trait("AC", "AC-01")]
    public async Task ExtractAsync_EncryptedPdf_ReportsPasswordProtected(string fileName)
    {
        // A PdfPig-generated page was encrypted with pypdf; extraction needs no test-time tooling.
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "pdf", fileName);

        var error = await Assert.ThrowsAsync<DocumentProcessingException>(() =>
            new PdfDocumentExtractor().ExtractAsync(path, null, CancellationToken));

        error.Code.Should().Be(DocumentErrorCode.PasswordProtected);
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
                Assert.Throws<IOException>(() => File.Delete(fixture.Path));
            }
        }

        File.Delete(fixture.Path);

        File.Exists(fixture.Path).Should().BeFalse();
    }

    [Fact]
    [Trait("AC", "AC-02")]
    public async Task ReadBlocksAsync_FileOverSizeThreshold_CompletesWithLargeDocumentWarning()
    {
        using var fixture = CreateTextPages(1);
        const long threshold = 500L * 1024 * 1024;
        byte[] tinyPdf = await File.ReadAllBytesAsync(fixture.Path, CancellationToken);
        int footer = tinyPdf.AsSpan().LastIndexOf("startxref"u8);
        await using (var file = File.OpenWrite(fixture.Path))
        {
            // Keep all original cross-reference offsets and repeat the footer after the padding.
            file.Position = threshold;
            await file.WriteAsync(tinyPdf.AsMemory(footer), CancellationToken);
        }

        await using var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, CancellationToken);
        List<Block> blocks = await ReadAllAsync(document, CancellationToken);

        blocks.Should().ContainSingle().Which.Text.Should().Be("Synthetic text on physical page 1 with several words.");
        var warning = document.Warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(ExtractionWarningCode.LargeDocument);
        warning.Value.Should().Be(threshold + tinyPdf.Length - footer);
    }

    private static PdfFixture CreateTextPages(int count)
    {
        var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            for (int page = 1; page <= count; page++)
            {
                PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, $"Synthetic text on physical page {page} with several words.", 750);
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
