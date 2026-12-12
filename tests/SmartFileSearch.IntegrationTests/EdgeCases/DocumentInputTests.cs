using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using SmartFileSearch.IntegrationTests.ApplicationServices;
using SmartFileSearch.TestFixtures;
using Xunit;

using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;
using PageSize = UglyToad.PdfPig.Content.PageSize;

namespace SmartFileSearch.IntegrationTests.EdgeCases;

public sealed class DocumentInputTests
{
    private const string Text = "Calibration confirms the precision of the instrument.";

    [Fact]
    public async Task IndexAsync_ScannedPdf_ReturnsNoTextLayerWithoutPublishing()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        using var pdf = new PdfFixture();
        pdf.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, Text, 720);
            for (int page = 0; page < 9; page++)
            {
                PdfFixture.AddLine(PdfFixture.AddScanPage(builder), font, "123", 800);
            }
        });

        var outcome = await fixture.Indexing.IndexAsync(pdf.Path, new(), null, token);

        await AssertFailedWithoutIndexAsync(fixture, outcome, DocumentErrorCode.NoTextLayer, token);
    }

    [Fact]
    public async Task IndexAsync_PartiallyScannedPdf_PublishesAndReportsScanPages()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        using var pdf = new PdfFixture();
        pdf.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, Text, 720);
            PdfFixture.AddScanPage(builder);
            PdfFixture.AddScanPage(builder);
        });

        var outcome = await fixture.Indexing.IndexAsync(pdf.Path, new(), null, token);

        Assert.Equal(IndexingStatus.Indexed, outcome.Status);
        var document = Assert.IsType<DocumentRecord>(outcome.Document);
        Assert.Equal(IndexState.Ready, document.IndexState);
        var scan = Assert.Single(outcome.Warnings, warning => warning.Code == ExtractionWarningCode.PartiallyScanned);
        Assert.Equal([2, 3], scan.Pages.AsEnumerable());
        var search = await fixture.Search.SearchAsync(document.DocumentId, new SearchQuery("calibration"), token);
        Assert.Single(search.Response!.Results);
    }

    [Theory]
    [InlineData("password-protected.pdf", true)]
    [InlineData("owner-encrypted.pdf", false)]
    public async Task IndexAsync_EncryptedPdf_UsesUserPasswordRequirement(string name, bool userPassword)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "pdf", name);

        var outcome = await fixture.Indexing.IndexAsync(path, new(), null, token);

        if (userPassword)
        {
            await AssertFailedWithoutIndexAsync(fixture, outcome, DocumentErrorCode.PasswordProtected, token);
        }
        else
        {
            Assert.Equal(IndexingStatus.Indexed, outcome.Status);
            Assert.Equal(IndexState.Ready, outcome.Document!.IndexState);
            var search = await fixture.Search.SearchAsync(outcome.Document.DocumentId, new SearchQuery("payment"), token);
            Assert.NotEmpty(search.Response!.Results);
        }
    }

    [Theory]
    [InlineData(FileFormat.Pdf)]
    [InlineData(FileFormat.Docx)]
    public async Task IndexAsync_NativeSignatureWithWrongExtension_UsesNativeExtractor(FileFormat expected)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        using var pdf = new PdfFixture();
        string path = Path.Combine(fixture.Paths.DataDirectory, "native.txt");
        if (expected == FileFormat.Pdf)
        {
            pdf.Write(builder => PdfFixture.AddLine(builder.AddPage(PageSize.A4), PdfFixture.LatinFont(builder), Text, 720));
            File.Copy(pdf.Path, path);
        }
        else
        {
            WriteDocx(path, Text);
        }

        var outcome = await fixture.Indexing.IndexAsync(path, new(), null, token);

        Assert.Equal(IndexingStatus.Indexed, outcome.Status);
        Assert.Equal(expected, outcome.Document!.Format);
        var search = await fixture.Search.SearchAsync(outcome.Document.DocumentId, new SearchQuery("calibration"), token);
        Assert.Single(search.Response!.Results);
    }

    [Theory]
    [InlineData("empty.pdf")]
    [InlineData("empty.docx")]
    [InlineData("empty.txt")]
    [InlineData("empty.md")]
    public async Task IndexAsync_EmptyDocument_ReturnsEmptyDocumentWithoutPublishing(string name)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        using var pdf = new PdfFixture();
        string path = Path.Combine(fixture.Paths.DataDirectory, name);
        switch (name)
        {
            case "empty.pdf":
                pdf.Write(builder => builder.AddPage(PageSize.A4));
                File.Copy(pdf.Path, path);
                break;
            case "empty.docx":
                WriteDocx(path, "");
                break;
            default:
                await File.WriteAllTextAsync(path, "", token);
                break;
        }

        var outcome = await fixture.Indexing.IndexAsync(path, new(), null, token);

        await AssertFailedWithoutIndexAsync(fixture, outcome, DocumentErrorCode.EmptyDocument, token);
    }

    internal static async Task AssertFailedWithoutIndexAsync(ApplicationTestLibrary fixture, IndexingOutcome outcome,
        DocumentErrorCode code, CancellationToken cancellationToken)
    {
        Assert.Equal(IndexingStatus.Failed, outcome.Status);
        Assert.Equal(code, outcome.ErrorCode);
        var record = Assert.IsType<DocumentRecord>(outcome.Document);
        Assert.Equal(IndexState.Failed, record.IndexState);
        Assert.Equal(record, await fixture.Documents.GetAsync(record.DocumentId, cancellationToken));
        string index = fixture.Paths.GetIndexDirectory(record.DocumentId);
        Assert.False(Directory.Exists(index));
        Assert.False(Directory.Exists(index + ".building"));
    }

    private static void WriteDocx(string path, string text)
    {
        using var package = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        package.AddMainDocumentPart().Document = new Document(new Body(new Paragraph(new Run(new Text(text)))));
    }
}
