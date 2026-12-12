using System.IO.Compression;
using System.Text;
using AwesomeAssertions;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.DocumentProcessing.FormatDetection;
using SmartFileSearch.DocumentProcessing.Pdf;
using Xunit;

using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.UnitTests.DocumentProcessing.FormatDetection;

[Trait("AC", "AC-01")]
public sealed class DocumentFormatDetectorTests
{
    [Theory]
    [InlineData(0, FileFormat.Pdf)]
    [InlineData(1019, FileFormat.Pdf)]
    [InlineData(1020, null)]
    [InlineData(1024, null)]
    public void Detect_PdfMarkerAndWrongExtension_RecognizesOnlyTheHeaderWindow(int offset, FileFormat? expected)
    {
        using var file = new TemporarySource(".txt");
        byte[] data = new byte[1100];
        "%PDF-1.7"u8.CopyTo(data.AsSpan(offset));
        File.WriteAllBytes(file.Path, data);
        var extractor = new PdfDocumentExtractor();

        var detected = new DocumentFormatDetector().Detect(file.Path, data.AsSpan(0, 8));

        detected.Should().Be(expected);
        extractor.CanHandle(file.Path, data).Should().Be(expected == FileFormat.Pdf);
        extractor.Format.Should().Be(FileFormat.Pdf);
    }

    [Theory]
    [InlineData(true, true, FileFormat.Docx)]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    [InlineData(false, false, null)]
    public void Detect_ZipArchiveWithWrongExtension_RequiresBothWordEntries(bool contentTypes, bool document,
        FileFormat? expected)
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
    [InlineData(".txt", FileFormat.Txt)]
    [InlineData(".TEXT", FileFormat.Txt)]
    [InlineData(".log", FileFormat.Txt)]
    [InlineData(".md", FileFormat.Markdown)]
    [InlineData(".Markdown", FileFormat.Markdown)]
    [InlineData(".pdf", FileFormat.Pdf)]
    [InlineData(".docx", FileFormat.Docx)]
    [InlineData(".unknown", null)]
    public void Detect_NonBinaryWithoutSignature_UsesSupportedExtensions(string extension, FileFormat? expected)
    {
        using var file = new TemporarySource(extension);
        File.WriteAllText(file.Path, "Local text\nplain or markdown\n");

        var detected = new DocumentFormatDetector().Detect(file.Path, "Local te"u8);

        detected.Should().Be(expected);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(8191, null)]
    [InlineData(8192, FileFormat.Markdown)]
    public void Detect_MarkdownWithNul_ChecksExactlyFirstEightKiB(int nulOffset, FileFormat? expected)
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

        detected.Should().Be(FileFormat.Docx);
    }

    [Theory]
    [InlineData(".txt", 1200, FileFormat.Txt)]
    [InlineData(".md", 1201, FileFormat.Markdown)]
    [InlineData(".md", 65001, FileFormat.Markdown)]
    public void Detect_BomPrecedesBinaryChecks_RecognizesEncodedText(string extension, int codePage, FileFormat expected)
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

        new DocumentFormatDetector().Detect(file.Path, data).Should().Be(FileFormat.Txt);
    }

    [Theory]
    [InlineData("PDF version: \"%PDF-1.7\"", FileFormat.Markdown)]
    [InlineData("%PDF-1.7", FileFormat.Pdf)]
    public void Detect_PdfMarkerInNulFreeMarkdown_RecognizesPdfOnlyAtStart(string text, FileFormat expected)
    {
        using var file = new TemporarySource(".md");
        byte[] data = Encoding.UTF8.GetBytes(text);
        File.WriteAllBytes(file.Path, data);

        new DocumentFormatDetector().Detect(file.Path, data).Should().Be(expected);
        new PdfDocumentExtractor().CanHandle(file.Path, data).Should().Be(expected == FileFormat.Pdf);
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

        detector.Detect(file.Path, data.AsSpan(0, 8)).Should().Be(FileFormat.Docx);
        detector.Detect(file.Path, data).Should().Be(FileFormat.Docx);
        new PdfDocumentExtractor().CanHandle(file.Path, data).Should().BeFalse();
    }

    private sealed class TemporarySource(string extension) : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sfs-{Guid.NewGuid():N}{extension}");

        public void Dispose() => File.Delete(Path);
    }
}
