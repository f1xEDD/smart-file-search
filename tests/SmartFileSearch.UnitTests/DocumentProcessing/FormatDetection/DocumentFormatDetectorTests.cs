using System.IO.Compression;
using System.Text;
using AwesomeAssertions;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.DocumentProcessing.FormatDetection;
using SmartFileSearch.DocumentProcessing.Pdf;
using Xunit;

namespace SmartFileSearch.UnitTests.DocumentProcessing.FormatDetection;

[Trait("AC", "AC-01")]
public sealed class DocumentFormatDetectorTests
{
    [Theory]
    [InlineData(0, DocumentFormat.Pdf)]
    [InlineData(1019, DocumentFormat.Pdf)]
    [InlineData(1020, null)]
    [InlineData(1024, null)]
    public void Detect_PdfMarkerAndWrongExtension_RecognizesOnlyTheHeaderWindow(int offset, DocumentFormat? expected)
    {
        using var file = new TemporarySource(".txt");
        byte[] data = new byte[1100];
        "%PDF-1.7"u8.CopyTo(data.AsSpan(offset));
        File.WriteAllBytes(file.Path, data);
        var extractor = new PdfDocumentExtractor();

        var detected = new DocumentFormatDetector().Detect(file.Path, data.AsSpan(0, 8));

        detected.Should().Be(expected);
        extractor.CanHandle(file.Path, data).Should().Be(expected == DocumentFormat.Pdf);
        extractor.Format.Should().Be(DocumentFormat.Pdf);
    }

    [Theory]
    [InlineData(true, true, DocumentFormat.Docx)]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    [InlineData(false, false, null)]
    public void Detect_ZipArchiveWithWrongExtension_RequiresBothWordEntries(bool contentTypes, bool document,
        DocumentFormat? expected)
    {
        using var file = new TemporarySource(".log");
        using (var archive = ZipFile.Open(file.Path, ZipArchiveMode.Create))
        {
            archive.CreateEntry("unrelated.txt");
            if (contentTypes)
            {
                archive.CreateEntry("[Content_Types].xml");
            }

            if (document)
            {
                archive.CreateEntry("word/document.xml");
            }
        }

        var detected = new DocumentFormatDetector().Detect(file.Path, File.ReadAllBytes(file.Path).AsSpan(0, 8));

        detected.Should().Be(expected);
        using var exclusive = File.Open(file.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        exclusive.Length.Should().BeGreaterThan(8);
    }

    [Theory]
    [InlineData(".txt", DocumentFormat.Txt)]
    [InlineData(".TEXT", DocumentFormat.Txt)]
    [InlineData(".log", DocumentFormat.Txt)]
    [InlineData(".md", DocumentFormat.Markdown)]
    [InlineData(".Markdown", DocumentFormat.Markdown)]
    [InlineData(".pdf", DocumentFormat.Pdf)]
    [InlineData(".docx", DocumentFormat.Docx)]
    [InlineData(".unknown", null)]
    public void Detect_NonBinaryWithoutSignature_UsesSupportedExtensions(string extension, DocumentFormat? expected)
    {
        using var file = new TemporarySource(extension);
        File.WriteAllText(file.Path, "Local text\nplain or markdown\n");

        var detected = new DocumentFormatDetector().Detect(file.Path, "Local te"u8);

        detected.Should().Be(expected);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(8191, null)]
    [InlineData(8192, DocumentFormat.Markdown)]
    public void Detect_MarkdownWithNul_ChecksExactlyFirstEightKiB(int nulOffset, DocumentFormat? expected)
    {
        using var file = new TemporarySource(".md");
        byte[] data = new byte[8193];
        Array.Fill(data, (byte)'a');
        data[nulOffset] = 0;
        File.WriteAllBytes(file.Path, data);

        var detected = new DocumentFormatDetector().Detect(file.Path, data.AsSpan(0, 8));
        var detectedFromFullHeader = new DocumentFormatDetector().Detect(file.Path, data);

        detected.Should().Be(expected);
        detectedFromFullHeader.Should().Be(expected);
    }

    [Fact]
    public void Detect_TruncatedZipWithDocxExtension_ReturnsDocx()
    {
        using var file = new TemporarySource(".docx");
        byte[] data = "PK\x03\x04 truncated"u8.ToArray();
        File.WriteAllBytes(file.Path, data);

        var detected = new DocumentFormatDetector().Detect(file.Path, data);

        detected.Should().Be(DocumentFormat.Docx);
    }

    [Theory]
    [InlineData(".txt", 1200, DocumentFormat.Txt)]
    [InlineData(".md", 1201, DocumentFormat.Markdown)]
    [InlineData(".md", 65001, DocumentFormat.Markdown)]
    public void Detect_BomPrecedesBinaryChecks_RecognizesEncodedText(string extension, int codePage, DocumentFormat expected)
    {
        using var file = new TemporarySource(extension);
        Encoding encoding = Encoding.GetEncoding(codePage);
        byte[] data = [.. encoding.GetPreamble(), .. encoding.GetBytes("Привет")];
        File.WriteAllBytes(file.Path, data);

        var detector = new DocumentFormatDetector();

        detector.Detect(file.Path, data.AsSpan(0, 1)).Should().Be(expected);
        detector.Detect(file.Path, data).Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    public void Detect_EmptyOrThreeByteText_UsesExtension(string text)
    {
        using var file = new TemporarySource(".txt");
        byte[] data = Encoding.UTF8.GetBytes(text);
        File.WriteAllBytes(file.Path, data);

        new DocumentFormatDetector().Detect(file.Path, data).Should().Be(DocumentFormat.Txt);
    }

    [Theory]
    [InlineData("PDF version: \"%PDF-1.7\"", DocumentFormat.Markdown)]
    [InlineData("%PDF-1.7", DocumentFormat.Pdf)]
    public void Detect_PdfMarkerInNulFreeMarkdown_RecognizesPdfOnlyAtStart(string text, DocumentFormat expected)
    {
        using var file = new TemporarySource(".md");
        byte[] data = Encoding.UTF8.GetBytes(text);
        File.WriteAllBytes(file.Path, data);

        new DocumentFormatDetector().Detect(file.Path, data).Should().Be(expected);
        new PdfDocumentExtractor().CanHandle(file.Path, data).Should().Be(expected == DocumentFormat.Pdf);
    }

    [Fact]
    public void Detect_WordArchiveContainingPdfMarker_ReturnsDocxForAnyHeaderLength()
    {
        using var file = new TemporarySource(".pdf");
        using (var archive = ZipFile.Open(file.Path, ZipArchiveMode.Create))
        {
            archive.CreateEntry("embedded-%PDF-1.7.txt");
            archive.CreateEntry("[Content_Types].xml");
            archive.CreateEntry("word/document.xml");
        }

        byte[] data = File.ReadAllBytes(file.Path);
        var detector = new DocumentFormatDetector();

        detector.Detect(file.Path, data.AsSpan(0, 8)).Should().Be(DocumentFormat.Docx);
        detector.Detect(file.Path, data).Should().Be(DocumentFormat.Docx);
        new PdfDocumentExtractor().CanHandle(file.Path, data).Should().BeFalse();
    }

    private sealed class TemporarySource(string extension) : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sfs-{Guid.NewGuid():N}{extension}");

        public void Dispose() => File.Delete(Path);
    }
}
