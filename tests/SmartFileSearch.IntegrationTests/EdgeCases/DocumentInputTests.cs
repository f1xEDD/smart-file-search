using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using SmartFileSearch.DocumentProcessing.Text;
using SmartFileSearch.Infrastructure.Storage;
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
    [Trait("AC", "AC-01")]
    public async Task IndexAsync_LongUnicodeReadOnlyPath_KeepsSourceUnchanged()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string directory = Directory.CreateDirectory(Path.Combine(fixture.Paths.DataDirectory, new string('a', 150),
            new string('б', 150))).FullName;
        string path = Path.Combine(directory, "проверка.txt");
        await File.WriteAllTextAsync(path, Text, token);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var outcome = await fixture.Indexing.IndexAsync(path, new(), null, token);
            Assert.Equal(IndexingStatus.Indexed, outcome.Status);
            Assert.Equal(path, outcome.Document!.FilePath);
            Assert.Equal(Text, await File.ReadAllTextAsync(path, token));
            Assert.Equal(FileAttributes.ReadOnly, File.GetAttributes(path) & FileAttributes.ReadOnly);
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    [Trait("AC", "AC-12")]
    public async Task IndexAsync_WindowsUncSource_RejectsBeforeCreatingLibrary()
    {
        if (!OperatingSystem.IsWindows()) return;

        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var outcome = await fixture.Indexing.IndexAsync(@"\\example.invalid\share\manual.txt", new(), null, token);
        Assert.Equal(IndexingStatus.Failed, outcome.Status);
        Assert.Equal(DocumentErrorCode.SourceUnavailable, outcome.ErrorCode);
        Assert.False(File.Exists(fixture.Paths.DatabasePath));
    }

    [Fact]
    [Trait("AC", "AC-12")]
    public async Task StoragePaths_DataDirectoryAlias_OpensLibraryAtTargetAndRejectsLinkedIndexDirectory()
    {
        using var fixture = new ApplicationTestLibrary();
        string root = fixture.Paths.DataDirectory;
        string data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        string outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
        string alias = Path.Combine(root, "alias");
        CreateLink(alias, data, directory: true);
        var token = TestContext.Current.CancellationToken;
        using (var library = new LocalSearchLibrary(alias))
        {
            Assert.Empty(await library.Documents.ListAsync(token));
        }

        Assert.Equal(data, new StoragePaths(alias).DataDirectory);
        Assert.True(File.Exists(Path.Combine(data, "app.db")));
        Assert.False(File.Exists(Path.Combine(root, "app.db")));
        CreateLink(Path.Combine(data, "indexes"), outside, directory: true);
        Assert.Throws<IOException>(() => new StoragePaths(alias));
    }

    [Theory]
    [Trait("AC", "AC-12")]
    [InlineData(@"\\?\Volume{00000000-0000-0000-0000-000000000001}\manual.txt")]
    [InlineData(@"\\.\Volume{00000000-0000-0000-0000-000000000001}\manual.txt")]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume9876\manual.txt")]
    public void Resolve_WindowsLocalVolumePath_RecognizesDeviceRootWithoutAnExistingMount(string path)
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.Equal(path, LocalPath.Resolve(path));
    }

    [Theory]
    [Trait("AC", "AC-12")]
    [InlineData(@"\\example.invalid\share\manual.txt")]
    [InlineData(@"\\?\UNC\example.invalid\share\manual.txt")]
    [InlineData(@"\\?\GLOBALROOT\Device\Mup\example.invalid\share\manual.txt")]
    public void Resolve_WindowsNetworkNamespace_RejectsBeforeResolvingComponents(string path)
    {
        if (!OperatingSystem.IsWindows()) return;

        var error = Assert.Throws<IOException>(() => LocalPath.Resolve(path));
        Assert.Contains("Network paths", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "AC-12")]
    public async Task IndexAsync_LocalSourceAlias_PassesResolvedTargetToExtractor()
    {
        var token = TestContext.Current.CancellationToken;
        var extractor = new RecordingExtractor();
        using var fixture = new ApplicationTestLibrary(services =>
        {
            services.RemoveAll<IDocumentExtractor>();
            services.AddSingleton<IDocumentExtractor>(extractor);
        });
        string target = await fixture.WriteTextAsync("source.without-text-extension", Text, token);
        string alias = Path.Combine(fixture.Paths.DataDirectory, "alias.txt");
        CreateLink(alias, target, directory: false);

        var outcome = await fixture.Indexing.IndexAsync(alias, new(), null, token);

        Assert.Equal(IndexingStatus.Indexed, outcome.Status);
        Assert.Equal(target, extractor.OpenedPath);
        Assert.Equal(alias, outcome.Document!.FilePath);
    }

    [Fact]
    [Trait("AC", "AC-12")]
    public async Task ListAsync_StoredWindowsUncSource_ReportsUnavailableAndKeepsReadyIndex()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows UNC path required.");

        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string source = await fixture.WriteTextAsync("source.txt", Text, token);
        var indexed = await fixture.Indexing.IndexAsync(source, new(), null, token);
        Assert.Equal(IndexingStatus.Indexed, indexed.Status);
        string unc = $@"\\localhost\{source[0]}$\{source[3..]}";
        Assert.SkipUnless(File.Exists(unc), "The loopback admin share for the synthetic file is unavailable.");
        await fixture.Services.GetRequiredService<DocumentLibrary>()
            .UpdateAsync(indexed.Document! with { FilePath = unc }, token);

        var item = Assert.Single(await fixture.Documents.ListAsync(token));

        Assert.Equal(unc, item.Document.FilePath);
        Assert.Equal(IndexState.Ready, item.Document.IndexState);
        Assert.False(item.SourceExists);
    }

    [Theory]
    [InlineData("log.txt")]
    [InlineData("log.md")]
    public async Task IndexAsync_TrailingFilePadding_IndexesTheText(string name)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string path = await fixture.WriteTextAsync(name, Text + new string('\0', 16_390) + "\u001A", token);

        var outcome = await fixture.Indexing.IndexAsync(path, new(), null, token);

        Assert.Equal(IndexingStatus.Indexed, outcome.Status);
        var search = await fixture.Search.SearchAsync(outcome.Document!.DocumentId, new SearchQuery("calibration"), token);
        Assert.Equal(Text, Assert.Single(search.Response!.Results).Text);
    }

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

    private static void CreateLink(string path, string target, bool directory)
    {
        try
        {
            if (directory) Directory.CreateSymbolicLink(path, target);
            else File.CreateSymbolicLink(path, target);
        }
        catch (IOException exception) when (OperatingSystem.IsWindows() && (exception.HResult & 0xFFFF) == 1314)
        {
            Assert.Skip("Windows symbolic link creation requires Developer Mode or the create-link privilege.");
        }
    }

    private sealed class RecordingExtractor : IDocumentExtractor
    {
        private readonly TxtDocumentExtractor _text = new();
        public FileFormat Format => _text.Format;
        public string? OpenedPath { get; private set; }

        public bool CanHandle(string path, ReadOnlySpan<byte> header) => _text.CanHandle(path, header);

        public Task<ExtractedDocument> ExtractAsync(string path, IProgress<SmartFileSearch.Core.Documents.IndexingProgress>? progress,
            CancellationToken cancellationToken)
        {
            OpenedPath = path;
            return _text.ExtractAsync(path, progress, cancellationToken);
        }
    }
}
