using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Answers;
using SmartFileSearch.Application.Preview;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.History;
using SmartFileSearch.Core.Search;
using SmartFileSearch.TestFixtures;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using Xunit;
using Format = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class SearchResultsTests
{
    [Fact]
    public async Task Render_ReadmeShowcase_CapturesBothThemes()
    {
        if (Environment.GetEnvironmentVariable("SFS_README") != "1") return;

        using var data = new TestData();
        using var file = new PdfFixture();
        string[] headings = ["Late returns", "Manager approval", "Daily reconciliation", "Card statements"];
        string[][] lines =
        [
            ["To refund payments after closing your shift,", "open Sales history, find the original receipt", "and select Refund."],
            ["Ask a manager to approve the reversal.", "Return the funds to the original card."],
            ["Record the refund reference in the next", "shift report. Keep both receipts on file."],
            ["A card refund can take up to five business", "days to appear on a customer statement."]
        ];
        file.Write(builder =>
        {
            var regular = PdfFixture.LatinFont(builder);
            var bold = builder.AddStandard14Font(Standard14Font.HelveticaBold);
            for (int i = 0; i < lines.Length; i++)
            {
                var page = builder.AddPage(PageSize.A4);
                PdfFixture.AddLine(page, bold, $"OPERATIONS     /     POINT OF SALE                                     0{i + 1}", 676, 54, 14);
                PdfFixture.AddLine(page, bold, headings[i], 606, 54, 38);
                PdfFixture.AddLine(page, regular, "Use the register that issued the receipt.", 554, 54, 22);
                for (int j = 0; j < lines[i].Length; j++)
                    PdfFixture.AddLine(page, regular, lines[i][j], 485 - j * 32, 54, 23);
                PdfFixture.AddLine(page, bold, "Before you confirm", 350, 54, 26);
                PdfFixture.AddLine(page, regular, "Check the amount and the last four digits", 308, 54, 22);
                PdfFixture.AddLine(page, regular, "of the card against the printed receipt.", 276, 54, 22);
                PdfFixture.AddLine(page, regular, "Never reopen a settled batch.", 220, 54, 22);
            }
        });
        string path = Path.Combine(data.Path, "Store guide.pdf");
        File.Copy(file.Path, path);
        var handbook = PreviewSamples.Describe(path, Format.Pdf);
        var checklist = TestDocumentService.Item(Path.Combine(data.Path, "Release checklist.docx"));
        var notes = TestDocumentService.Item(Path.Combine(data.Path, "Field notes.md"));
        var now = DateTimeOffset.UtcNow;
        var source = new TestDocumentService
        {
            Items = [handbook,
                checklist with { Document = checklist.Document with { Format = Format.Docx, SizeBytes = 48640, IndexedAtUtc = now.AddDays(-1) } },
                notes with { Document = notes.Document with { Format = Format.Markdown, SizeBytes = 6210, IndexedAtUtc = now.AddDays(-3) } }]
        };

        var rows = lines.Select((parts, i) =>
        {
            string text = string.Join(' ', parts);
            int page = i + 1;
            return NewResult(text, i, Hits(text, "refund", "payments", "shift", "closing"),
                i >= 2 ? RelevanceTier.Medium : RelevanceTier.High) with
            {
                Location = new(0, text.Length, page, page, regions: [new(page, 50, 479 - (parts.Length - 1) * 32, 545, 506)]),
                SectionPath = new([headings[i]]),
                SemanticOnly = i == 1
            };
        }).ToArray();
        var search = new FakeSearch { Respond = (_, _) => Task.FromResult(Success(rows)) };
        var answers = new FakeAnswers
        {
            Result = Final(AnswerOutcome.Completed) with
            {
                Text = "Open Sales history, find the receipt and select Refund [1]. Ask a manager to approve the refund to the original card [2].",
                Citations = [new(1, rows[0]), new(2, rows[1])]
            }
        };
        using var host = CreateHost(data, source, search, configure: services => services.AddSingleton<IAnswerService>(answers));
        var history = host.Services.GetRequiredService<IQueryHistory>();
        foreach (string query in new[] { "Print a duplicate receipt", "Daily cash reconciliation" })
            await history.AddAsync(new(query, SearchMode.Smart, handbook.Document.DocumentId, DateTimeOffset.UtcNow), Token);

        string directory = Directory.CreateDirectory(Path.Combine(TestData.RepositoryRoot, "artifacts", "readme")).FullName;
        await InWindowAsync(host, async (window, vm) =>
        {
            vm.SelectedDocument = vm.VisibleDocuments.Single(row => row.Name == handbook.Document.FileName);
            vm.QueryText = "How do I refund payments after closing my shift?";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();
            Dispatcher.UIThread.RunJobs();
            var body = Find<AnswerBody>(ResultsView(window), "AnswerTextBody");
            Click(window, body.GetVisualDescendants().OfType<Button>().First());
            window.MouseMove(new Point(295, 15));
            await vm.FinishPendingWorkAsync();
            var preview = Assert.IsType<DocumentPreview>(vm.SourcePreview);
            var matches = await preview.Matches;
            var view = ResultsView(window);
            var canvas = Find<Canvas>(view, "SourceCanvas");
            var counter = Find<TextBlock>(view, "MatchCounter");
            await UntilAsync(() => counter.Text == $"1 of {matches.Length}");
            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
            {
                vm.SetThemeCommand.Execute(theme);
                Dispatcher.UIThread.RunJobs();
                await UntilAsync(() => canvas.GetVisualDescendants().OfType<Image>().Any());
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                Assert.Equal(new PixelSize(1280, 800), frame.PixelSize);
                frame.Save(Path.Combine(directory, $"results-{theme.ToString().ToLowerInvariant()}.png"), PngBitmapEncoderOptions.Default);
            }
        });
    }
}
