using System.Text;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.DocumentProcessing.Markdown;
using SmartFileSearch.DocumentProcessing.Text;
using Xunit;

namespace SmartFileSearch.UnitTests.DocumentProcessing.Text;

public sealed class TxtDocumentExtractorTests
{
    [Theory]
    [Trait("AC", "AC-01")]
    [InlineData(65001, true)]
    [InlineData(65001, false)]
    [InlineData(1200, true)]
    [InlineData(1201, true)]
    [InlineData(12000, true)]
    [InlineData(12001, true)]
    [InlineData(1251, false)]
    public async Task ReadBlocksAsync_EncodingMatrix_DecodesTxtAndMarkdown(int codePage, bool hasBom)
    {
        const string phrase = "Бирюзовый кварц";
        using var source = new ExtractionTestSource();
        Encoding encoding = CodePagesEncodingProvider.Instance.GetEncoding(codePage) ?? Encoding.GetEncoding(codePage);
        foreach (var (extension, extractor) in new (string, IDocumentExtractor)[]
                 { (".txt", new TxtDocumentExtractor()), (".md", new MarkdownDocumentExtractor()) })
        {
            string path = source.FilePath(extension);
            byte[] bytes = hasBom ? [.. encoding.GetPreamble(), .. encoding.GetBytes(phrase)] : encoding.GetBytes(phrase);
            await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
            Assert.True(extractor.CanHandle(path, bytes));
            var blocks = await ExtractionTestSource.ReadAsync(extractor, path, TestContext.Current.CancellationToken);
            Assert.Equal(phrase, Assert.Single(blocks).Text);
        }
    }

    [Theory]
    [InlineData('\0')]
    [InlineData('\u001A')]
    [InlineData('\u0005')]
    public async Task ReadBlocksAsync_LateBinaryControls_FailsInsteadOfSilentlyDroppingBinaryContent(char control)
    {
        using var source = new ExtractionTestSource();
        var token = TestContext.Current.CancellationToken;
        foreach (var (extension, extractor) in new (string, IDocumentExtractor)[]
                 { (".txt", new TxtDocumentExtractor()), (".md", new MarkdownDocumentExtractor()) })
        {
            string path = source.FilePath(extension);
            await File.WriteAllTextAsync(path, new string('a', 16_380) + new string(control, 32) + "synthetic suffix", token);
            var error = await Assert.ThrowsAsync<DocumentProcessingException>(() => ExtractionTestSource.ReadAsync(extractor, path, token));
            Assert.Equal(DocumentErrorCode.CorruptedDocument, error.Code);
            Assert.Contains("binary data", error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(65001)]
    [InlineData(1200)]
    public async Task ReadBlocksAsync_TrailingMixedPaddingAcrossBuffers_ReturnsOnlyText(int codePage)
    {
        const string phrase = "Synthetic calibration log.";
        using var source = new ExtractionTestSource();
        var token = TestContext.Current.CancellationToken;
        Encoding encoding = Encoding.GetEncoding(codePage);
        string padded = phrase + new string('\0', 16_390) + new string('\u001A', 16_390);
        foreach (var (extension, extractor) in new (string, IDocumentExtractor)[]
                 { (".txt", new TxtDocumentExtractor()), (".md", new MarkdownDocumentExtractor()) })
        {
            string path = source.FilePath(extension);
            byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(padded)];
            await File.WriteAllBytesAsync(path, bytes, token);

            Assert.True(extractor.CanHandle(path, bytes));
            var blocks = await ExtractionTestSource.ReadAsync(extractor, path, token);
            Assert.Equal(phrase, Assert.Single(blocks).Text);
        }
    }

    [Fact]
    public async Task ReadBlocksAsync_InvalidUtf8LateInFile_FallsBackForEntireDocument()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".txt");
        Encoding cp1251 = CodePagesEncodingProvider.Instance.GetEncoding(1251)!;
        byte[] bytes = [0xD0, 0xB0, 10, .. Enumerable.Repeat((byte)'x', 80_000), 10, 0xC6];
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
        var blocks = await ExtractionTestSource.ReadAsync(new TxtDocumentExtractor(), path, TestContext.Current.CancellationToken);
        Assert.StartsWith(cp1251.GetString([0xD0, 0xB0]), blocks[0].Text, StringComparison.Ordinal);
        Assert.Equal("Ж", blocks[^1].Text);
        Assert.Equal(3, blocks[^1].Location.LineStart);
    }

    [Fact]
    [Trait("AC", "AC-09")]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_ParagraphsAndControls_PreservesSourceLinesAndCanonicalOffsets()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".txt");
        await File.WriteAllTextAsync(path, "\r\nко\u00adд\tAB\u201112\u0085\u0005-\rперенос\n  \r\nконец",
            TestContext.Current.CancellationToken);
        var blocks = await ExtractionTestSource.ReadAsync(new TxtDocumentExtractor(), path, TestContext.Current.CancellationToken);
        Assert.Equal("код AB-12-\nперенос\nконец", ExtractionTestSource.AssertCanonical(blocks));
        Assert.Equal([(2, 3), (5, 5)], blocks.Select(block => (block.Location.LineStart!.Value, block.Location.LineEnd!.Value)));
        Assert.All(blocks, block =>
        {
            Assert.Equal(BlockKind.Paragraph, block.Kind);
            Assert.Empty(block.SectionPath.Headings);
            Assert.Null(block.Location.ParagraphIndex);
        });
    }

    [Fact]
    [Trait("AC", "AC-09")]
    [Trait("AC", "AC-10")]
    public async Task ReadBlocksAsync_LongLinesAndParagraph_SplitsAtSpaceOrScalarAndKeepsLineNumbers()
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(".txt");
        string word = new('a', 3990);
        string prefix = new('b', 3999);
        string shortLine = new('c', 2500);
        await File.WriteAllTextAsync(path, $"{word} {new string('z', 20)}\n{prefix}🙂suffix\n{shortLine}\n{shortLine}\nlast",
            TestContext.Current.CancellationToken);
        var blocks = await ExtractionTestSource.ReadAsync(new TxtDocumentExtractor(), path, TestContext.Current.CancellationToken);
        Assert.Equal([word, new string('z', 20), prefix, "🙂suffix", shortLine + "\n" + shortLine, "last"],
            blocks.Select(block => block.Text));
        Assert.Equal([(1, 1), (1, 1), (2, 2), (2, 2), (3, 4), (5, 5)],
            blocks.Select(block => (block.Location.LineStart!.Value, block.Location.LineEnd!.Value)));
        ExtractionTestSource.AssertCanonical(blocks);
    }

    [Theory]
    [InlineData(".txt")]
    [InlineData(".md")]
    public async Task ReadBlocksAsync_CancelAfterFirstBlock_StopsAndReleasesFile(string extension)
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(extension);
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(path, "first\n\nlast", token);
        IDocumentExtractor extractor = extension == ".txt" ? new TxtDocumentExtractor() : new MarkdownDocumentExtractor();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using (var document = await extractor.ExtractAsync(path, null, token))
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

    [Theory]
    [InlineData(".txt", false)]
    [InlineData(".md", false)]
    [InlineData(".txt", true)]
    [InlineData(".md", true)]
    public async Task ReadBlocksAsync_EmptyOrMalformedBom_ClassifiesFailure(string extension, bool corrupt)
    {
        using var source = new ExtractionTestSource();
        string path = source.FilePath(extension);
        byte[] bytes = corrupt ? [0xFF, 0xFE, 0x41] : " \n\t\n"u8.ToArray();
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
        IDocumentExtractor extractor = extension == ".txt" ? new TxtDocumentExtractor() : new MarkdownDocumentExtractor();
        var error = await Assert.ThrowsAsync<DocumentProcessingException>(() =>
            ExtractionTestSource.ReadAsync(extractor, path, TestContext.Current.CancellationToken));
        Assert.Equal(corrupt ? DocumentErrorCode.CorruptedDocument : DocumentErrorCode.EmptyDocument, error.Code);
    }
}
