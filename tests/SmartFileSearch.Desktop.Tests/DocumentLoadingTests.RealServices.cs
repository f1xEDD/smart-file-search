using Avalonia.Controls;
using Avalonia.Threading;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.TestFixtures;
using static SmartFileSearch.Desktop.Tests.HeadlessFixture;
using PageSize = UglyToad.PdfPig.Content.PageSize;
using Xunit;
using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class DocumentLoadingTests
{
    [Fact]
    [Trait("AC", "AC-27")]
    public async Task Initialize_IndexesDeletedWithDatabaseRetained_ShowsStaleLibraryEntry()
    {
        using var data = new TestData();
        string path = await WriteSourceAsync(data, "Retained.txt");
        using (var original = DesktopHost.Build(new(data.Path)))
        {
            await InWindowAsync(original, async (_, vm) =>
            {
                await vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { path });
                Assert.Equal(IndexingStatus.Indexed, vm.LastIndexingStatus);
            });
        }

        Directory.Delete(Path.Combine(data.Path, "indexes"), recursive: true);
        Assert.True(File.Exists(Path.Combine(data.Path, "app.db")));
        using var restarted = DesktopHost.Build(new(data.Path));
        await fixture.RunInWindowAsync(restarted, (_, vm) =>
        {
            var row = Assert.Single(vm.VisibleDocuments);
            Assert.Equal(IndexState.Stale, row.Item?.Document.IndexState);
            Assert.Equal(vm.Text["Stale"], row.Subtitle);
            Assert.True(row.HasWarning);
            return Task.CompletedTask;
        }, beforeShow: vm =>
        {
            Assert.False(vm.ShowModelHint);
            Assert.False(vm.NeedsModels);
            Assert.Empty(vm.AnswerModelMessage);
        }, cancellationToken: Token);
    }

    [Fact]
    [Trait("AC", "AC-27")]
    public async Task Initialize_InterruptedBuild_RemovesStagingAndOffersReindexOnTheCard()
    {
        using var data = new TestData();
        string path = await WriteSourceAsync(data, "Interrupted.txt");
        Guid id;
        using (var original = DesktopHost.Build(new(data.Path)))
        {
            var library = original.Services.GetRequiredService<IDocumentLibrary>();
            var registered = await library.OpenAsync(path, null, Token);
            id = registered.DocumentId;
            await library.UpdateAsync(registered with { IndexState = IndexState.Building }, Token);
        }
        string staging = Path.Combine(data.Path, "indexes", $"{id:D}.building");
        Directory.CreateDirectory(staging);

        using var restarted = DesktopHost.Build(new(data.Path));
        await InWindowAsync(restarted, async (_, vm) =>
        {
            Assert.False(Directory.Exists(staging));
            Assert.Null(vm.Notice);
            vm.SelectedDocument = Assert.Single(vm.VisibleDocuments);
            Assert.Equal(IndexState.Failed, vm.SelectedDocument?.Item?.Document.IndexState);
            Assert.Equal("Indexing did not finish", vm.Card?.Warning);
            Assert.True(vm.Card?.ShowWarningAction);
            await vm.ReindexCommand.ExecuteAsync(null);
            Assert.Equal(IndexState.Ready, vm.SelectedDocument?.Item?.Document.IndexState);
        });
    }

    [Fact]
    [Trait("AC", "AC-01")]
    [Trait("AC", "AC-19")]
    [Trait("AC", "AC-25")]
    [Trait("AC", "AC-26")]
    public async Task Open_RealTxtMarkdownDocxAndPdf_ReusesRebuildsAndDeletesThroughDesktop()
    {
        using var data = new TestData();
        int extractions = 0;
        using var host = DesktopHost.Build(new(data.Path), services =>
        {
            foreach (var descriptor in services.Where(item => item.ServiceType == typeof(IDocumentExtractor)).ToArray())
            {
                services.Remove(descriptor);
                services.AddSingleton<IDocumentExtractor>(provider => new CountingExtractor(
                    (IDocumentExtractor)ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!),
                    () => Interlocked.Increment(ref extractions)));
            }
        });
        const string sample = "A synthetic calibration report confirms the recorded reference measurement.";
        string txt = await WriteSourceAsync(data, "Measurements.txt");
        string md = Path.Combine(data.Path, "Field Notes.md");
        await File.WriteAllTextAsync(md, $"# Field Notes\n\n{sample}\n", Token);
        string docx = Path.Combine(data.Path, "Calibration Handbook.docx");
        using (var word = WordprocessingDocument.Create(docx, WordprocessingDocumentType.Document))
        {
            word.PackageProperties.Title = "Calibration handbook";
            word.PackageProperties.Creator = "Quality team";
            word.AddMainDocumentPart().Document = new Document(new Body(new Paragraph(new Run(new Text(sample)))));
        }
        using var pdf = new PdfFixture();
        pdf.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, sample, 600);
            PdfFixture.AddScanPage(builder);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, sample, 600);
        });
        string pdfPath = Path.Combine(data.Path, "Reference Manual.pdf");
        File.Copy(pdf.Path, pdfPath);
        using var scan = new PdfFixture();
        scan.Write(builder => PdfFixture.AddScanPage(builder));
        string scanPath = Path.Combine(data.Path, "Scan.pdf");
        File.Copy(scan.Path, scanPath);

        await InWindowAsync(host, async (window, vm) =>
        {
            foreach (var (path, format) in new[] { (txt, FileFormat.Txt), (md, FileFormat.Markdown),
                         (docx, FileFormat.Docx), (pdfPath, FileFormat.Pdf) })
            {
                int before = extractions;
                await vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { path });
                Assert.Equal(IndexingStatus.Indexed, vm.LastIndexingStatus);
                Assert.Equal(before + 1, extractions);
                Assert.True(vm.ShowCard);
                var row = Assert.IsType<DocumentRow>(vm.SelectedDocument);
                var document = Assert.IsType<DocumentRecord>(row.Item?.Document);
                Dispatcher.UIThread.RunJobs();
                Assert.Same(row, Find<ListBox>(window, "DocumentList").SelectedItem);
                Assert.Equal(format, document.Format);
                Assert.Equal(Path.GetFileName(path), row.Name);
                var card = Assert.IsType<DocumentCard>(vm.Card);
                Assert.Equal(path, card.Path);
                Assert.Contains(card.Details, field => field.Label == "Status" && field.Detail == "Ready");
                Assert.Contains(card.Details, field => field.Label == "Size" &&
                    field.Detail == DocumentRow.FormatSize(new FileInfo(path).Length, vm.Text));
                Assert.Contains(card.Details, field => field.Label == "Indexed at");
                if (format == FileFormat.Pdf)
                {
                    Assert.Contains(card.Details, field => field == new SettingsRow("Pages", "3"));
                    Assert.Contains("skipped: 2", card.Warning, StringComparison.Ordinal);
                }
                if (format == FileFormat.Docx)
                {
                    Assert.Contains(new SettingsRow("Title", "Calibration handbook"), card.Details);
                    Assert.Contains(new SettingsRow("Author", "Quality team"), card.Details);
                }

                await vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { path });
                Assert.Equal(IndexingStatus.Reused, vm.LastIndexingStatus);
                Assert.Equal(before + 1, extractions);
                Assert.Equal(document.IndexedAtUtc, vm.SelectedDocument?.Item?.Document.IndexedAtUtc);
                if (format == FileFormat.Pdf)
                {
                    Assert.Contains("skipped: 2", vm.Card?.Warning, StringComparison.Ordinal);
                }
            }

            await vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { scanPath });
            Assert.Equal(IndexingStatus.Failed, vm.LastIndexingStatus);
            Assert.Equal("No text layer", vm.Notice?.Title);
            Assert.DoesNotContain(vm.VisibleDocuments, row => row.Name == "Scan.pdf" && row.IsReady);

            var original = vm.VisibleDocuments.Single(row => row.Name == "Measurements.txt").Item!.Document;
            await File.AppendAllTextAsync(txt, " A new test reading was added.", Token);
            int beforeRebuild = extractions;
            await vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { txt });
            Assert.Equal(IndexingStatus.Indexed, vm.LastIndexingStatus);
            Assert.Equal(beforeRebuild + 1, extractions);
            var rebuilt = Assert.IsType<DocumentRecord>(vm.SelectedDocument?.Item?.Document);
            Assert.Equal(original.DocumentId, rebuilt.DocumentId);
            Assert.NotEqual(original.ContentSha256, rebuilt.ContentSha256);
            Assert.Equal(rebuilt.DocumentId, vm.VisibleDocuments[0].Id);

            var page = Find<DocumentView>(window, "DocumentPage");
            Click(window, Find<Button>(page, "DeleteIndex"));
            Assert.True(vm.HasDocumentConfirmation);
            Click(window, Find<Button>(window, "AcceptDocumentConfirmation"));
            await vm.FinishPendingWorkAsync().WaitAsync(WaitTimeout, Token);
            Assert.DoesNotContain(vm.VisibleDocuments, row => row.Id == rebuilt.DocumentId);
            Assert.True(File.Exists(txt));
        });
    }

    private sealed class CountingExtractor(IDocumentExtractor extractor, Action record) : IDocumentExtractor
    {
        public FileFormat Format => extractor.Format;
        public bool CanHandle(string path, ReadOnlySpan<byte> header) => extractor.CanHandle(path, header);

        public Task<ExtractedDocument> ExtractAsync(string path, IProgress<Core.Documents.IndexingProgress>? progress,
            CancellationToken cancellationToken)
        {
            record();
            return extractor.ExtractAsync(path, progress, cancellationToken);
        }
    }
}
