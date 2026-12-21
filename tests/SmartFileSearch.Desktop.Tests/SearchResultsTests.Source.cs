using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Answers;
using SmartFileSearch.Application.Preview;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Answers;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using Xunit;
using static SmartFileSearch.Desktop.Tests.PreviewSamples;
using Format = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class SearchResultsTests
{
    private static readonly int[] PreviewWidths = [1280, 960];
    private static string Followups => Path.Combine(TestData.RepositoryRoot, "artifacts", "t20a");
    private static string Artifacts => Path.Combine(TestData.RepositoryRoot, "artifacts", "t25");

    private static SearchResult Passage(Format format, bool citation, int page = 3)
    {
        long offset = (Entry.Length + 1) * Prefix;
        if (citation) offset += Title.Length + 1;
        string text = citation ? Line : Title + (format == Format.Pdf ? " " : "\n") + Line;
        return NewResult(text, highlights: Hits(text, "calibration")) with
        {
            Location = format == Format.Pdf ? new(offset, offset + text.Length, page, page,
                regions: [new(page, 54, 460, 450, citation ? 485 : 530)]) : new(offset, offset + text.Length)
        };
    }

    [Theory]
    [Trait("AC", "AC-V1")]
    [Trait("AC", "AC-V4")]
    [Trait("AC", "AC-V5")]
    [InlineData(Format.Docx)]
    [InlineData(Format.Markdown)]
    [InlineData(Format.Txt)]
    [InlineData(Format.Pdf)]
    public async Task Preview_CitationAndKeys_CentersSourceAndCyclesMatches(Format format)
    {
        using var data = new TestData();
        var item = Create(data.Path, format);
        var source = new TestDocumentService { Items = [item] };
        var result = Passage(format, false);
        var citation = Passage(format, true);
        var answers = new FakeAnswers
        {
            Result = Final(AnswerOutcome.Completed) with { Text = "Check before each shift [1].", Citations = [new(1, citation)] }
        };
        var search = new FakeSearch { Respond = (_, _) => Task.FromResult(Success(result)) };
        using var host = CreateHost(data, source, search, configure: services => services.AddSingleton<IAnswerService>(answers));
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "calibration";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();
            var view = ResultsView(window);
            var body = Find<AnswerBody>(view, "AnswerTextBody");
            Dispatcher.UIThread.RunJobs();
            Click(window, Assert.Single(body.GetVisualDescendants().OfType<Button>()));
            await vm.FinishPendingWorkAsync();
            var preview = Assert.IsType<DocumentPreview>(vm.SourcePreview);
            Assert.Equal(citation.Location, preview.Citation);
            Assert.Same(result, vm.SelectedResult!.Result);
            var scroll = Find<ScrollViewer>(view, "SourceScroll");
            var canvas = Find<Canvas>(view, "SourceCanvas");
            var counter = Find<TextBlock>(view, "MatchCounter");
            var hits = await preview.Matches;
            Assert.Equal(format == Format.Pdf ? 10 : 2, hits.Length);
            await UntilAsync(() => scroll.Offset.Y > 0 && counter.Text == (format == Format.Pdf ? "5 of 10" : "1 of 2"));
            Press(window, Key.F3, PhysicalKey.F3);
            Assert.Equal(format == Format.Pdf ? "6 of 10" : "2 of 2", counter.Text);
            Press(window, Key.F3, PhysicalKey.F3, RawInputModifiers.Shift);
            Assert.Equal(format == Format.Pdf ? "5 of 10" : "1 of 2", counter.Text);
            if (format == Format.Pdf)
            {
                var tools = Find<StackPanel>(view, "ZoomTools");
                Click(window, tools.Children.OfType<Button>().Single(b => b.Content?.ToString() == "100%"));
                await UntilAsync(() => scroll.Extent.Width > scroll.Viewport.Width + 150);
                Click(window, tools.Children.OfType<Button>().First());
                await UntilAsync(() => scroll.Extent.Width <= scroll.Viewport.Width + 1);
            }
            string directory = Directory.CreateDirectory(Path.Combine(Artifacts, "screenshots")).FullName;
            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
            foreach (var language in new[] { AppLanguage.Ru, AppLanguage.En })
            foreach (int width in PreviewWidths)
            {
                vm.SetThemeCommand.Execute(theme);
                vm.SetLanguageCommand.Execute(language);
                window.Width = width;
                Dispatcher.UIThread.RunJobs();
                await UntilAsync(() => canvas.Children.Count > 0 && canvas.Children.OfType<Border>().All(b => b.Child is not null));
                await Task.Delay(90, Token);
                Dispatcher.UIThread.RunJobs();
                Assert.True(canvas.Children.Count < preview.Blocks.Count);
                Assert.True(scroll.Offset.Y > 0);
                if (format is Format.Pdf or Format.Docx && width == 1280)
                    Assert.NotEmpty(canvas.GetVisualDescendants().OfType<Image>());
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                Assert.Equal(width, frame.PixelSize.Width);
                frame.Save(Path.Combine(directory, $"{format}-{theme}-{language}-{width}.png"), PngBitmapEncoderOptions.Default);
            }
        });
    }

    [Theory]
    [Trait("AC", "AC-V5")]
    [InlineData(AppLanguage.En, AppTheme.Light)]
    [InlineData(AppLanguage.En, AppTheme.Dark)]
    [InlineData(AppLanguage.Ru, AppTheme.Light)]
    [InlineData(AppLanguage.Ru, AppTheme.Dark)]
    public async Task Preview_UnsupportedFigure_DisplaysLocalizedCaption(AppLanguage language, AppTheme theme)
    {
        using var data = new TestData();
        string path = Path.Combine(data.Path, "workshop.md");
        await File.WriteAllTextAsync(path, $"# {Title}\n\n{Line}\n\n![Diagram](figure.wmf)\n\n![Oversized](large.png)\n\n{Note}", Token);
        using (var large = File.Create(Path.Combine(data.Path, "large.png"))) large.SetLength(32L * 1024 * 1024 + 1);
        await File.WriteAllBytesAsync(Path.Combine(data.Path, "figure.wmf"), [0xd7, 0xcd, 0xc6, 0x9a, .. new byte[64]], Token);
        var item = Describe(path, Format.Markdown);
        var search = new FakeSearch { Respond = (_, _) => Task.FromResult(Success(NewResult(Title))) };
        using var host = CreateHost(data, new TestDocumentService { Items = [item] }, search);
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "calibration";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();
            vm.SelectedResult = vm.Results[0];
            await UntilAsync(() => ResultsView(window).GetVisualDescendants().OfType<TextBlock>()
                .Any(block => block.Text == vm.Text["UnsupportedFigure"] && block.IsEffectivelyVisible));
            await UntilAsync(() => ResultsView(window).GetVisualDescendants().OfType<TextBlock>()
                .Any(block => block.Text == vm.Text["FigureTooLarge"] && block.IsEffectivelyVisible));
            SaveFollowup(window, $"figure-{theme}-{language}");
            vm.TrackPreviewWork(Task.FromException(new IOException()));
            await vm.FinishPendingWorkAsync();
        }, new(Language: language, Theme: theme));
    }

    private static void SaveFollowup(Window window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        string directory = Directory.CreateDirectory(Path.Combine(Followups, "screenshots")).FullName;
        frame.Save(Path.Combine(directory, name + ".png"), PngBitmapEncoderOptions.Default);
    }

    [Fact]
    [Trait("AC", "AC-V1")]
    public async Task Preview_PdfTruncatedAfterOpen_RendersSnapshot()
    {
        using var data = new TestData();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var item = Create(data.Path, Format.Pdf);
        var preview = Assert.IsType<DocumentPreview>(await DocumentPreview.OpenAsync(item.Document, "calibration",
            Passage(Format.Pdf, false), null, lifetime.Token));
        await File.WriteAllBytesAsync(item.Document.FilePath, [], Token);
        Assert.NotEmpty(preview.Render(preview.Target, 640, Token).Pixels);
        await preview.Matches;
        await lifetime.CancelAsync();
    }

    [Fact]
    [Trait("AC", "AC-V1")]
    public async Task Preview_LongText_ReadsDistantBlockAndCancels()
    {
        using var data = new TestData();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var item = Create(data.Path, Format.Txt);
        string path = item.Document.FilePath;
        string paragraph = new('x', 3500);
        await File.WriteAllTextAsync(path, string.Join("\n\n", Enumerable.Repeat(paragraph, 350).Append(Line)), Token);
        await using var stream = File.OpenRead(path);
        var record = item.Document with { SizeBytes = stream.Length,
            ContentSha256 = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream, Token)) };
        var result = NewResult(Line) with { Location = new(350 * 3501, 350 * 3501 + Line.Length) };
        var preview = Assert.IsType<DocumentPreview>(await DocumentPreview.OpenAsync(record, "calibration", result, null, stop.Token));
        Assert.Equal(350, preview.Target);
        Assert.Equal(Line, preview.Blocks[350].Text);
        await stop.CancelAsync();
        Assert.Throws<OperationCanceledException>(() => preview.Blocks[350]);
    }

    [Fact]
    [Trait("AC", "AC-V8")]
    public async Task Preview_MarkdownImages_RejectsRemoteAndEscapingReferences()
    {
        using var data = new TestData();
        var item = Create(data.Path, Format.Markdown);
        var preview = Assert.IsType<DocumentPreview>(await DocumentPreview.OpenAsync(item.Document, "calibration",
            Passage(Format.Markdown, false), null, Token));
        Assert.Throws<InvalidDataException>(() => preview.OpenImage("https://example.invalid/a.png", Token));
        Assert.Throws<InvalidDataException>(() => preview.OpenImage("%2e%2e/a.png", Token));
        Assert.Throws<InvalidDataException>(() => preview.OpenImage("//example.invalid/a.png", Token));
        string path = Path.Combine(data.Path, "drawing.png");
        await File.WriteAllBytesAsync(path, [137, 80, 78, 71], Token);
        using var local = preview.OpenImage("drawing.png", Token);
        Assert.Equal(137, local.ReadByte());
    }

    [Fact]
    [Trait("AC", "AC-V2")]
    public async Task Preview_Word_MapsFormattingAndPicturesToCanonicalOffsets()
    {
        using var data = new TestData();
        var item = Create(data.Path, Format.Docx);
        var preview = Assert.IsType<DocumentPreview>(await DocumentPreview.OpenAsync(item.Document, "calibration", Passage(Format.Docx, false), null, Token));
        Assert.Equal(Prefix, preview.Target);
        Assert.Equal(1, preview.Blocks[Prefix].Heading);
        var line = preview.Blocks[Prefix + 1];
        Assert.Equal(Line, line.Text);
        Assert.Contains(line.Style!.Runs, r => r.Bold && line.Text[r.Start..r.End] == "calibration");
        Assert.Contains(line.Style.Runs, r => r.Italic);
        Assert.StartsWith("1.", preview.Blocks[Prefix + 3].Text, StringComparison.Ordinal);
        var note = preview.Blocks[Prefix + 2].Style!;
        Assert.False(note.PageBreak);
        Assert.False(Assert.Single(note.Runs).Bold);
        Assert.Equal("FFFFFF", note.Runs[0].Color);
        Assert.Equal(["Pressure | sensor".Length, 5], preview.Blocks[Prefix + 4].Style!.CellLengths!);
        Assert.Equal([2, 1], preview.Blocks[Prefix + 4].Style!.Spans!);
        using var image = preview.OpenImage(Assert.Single(preview.Blocks[Prefix + 5].Style!.Images!), Token);
        Assert.True(image.Length > 100);
        await preview.Completion;
        File.SetLastWriteTimeUtc(item.Document.FilePath, DateTime.UtcNow.AddDays(-1));
        Assert.Throws<IOException>(() => preview.OpenImage(Assert.Single(preview.Blocks[Prefix + 5].Style!.Images!), Token));
    }

    [Theory]
    [Trait("AC", "AC-V2")]
    [InlineData(16, 16, 16, 16)]
    [InlineData(4, 3000, 4, 3000)]
    [InlineData(6000, 4000, 1200, 800)]
    [InlineData(4800, 3200, 1200, 800)]
    public Task Preview_ImageSizes_StayWithinPixelBudget(int width, int height, int expectedWidth, int expectedHeight) => fixture.Session.Dispatch(() =>
    {
        using var bitmap = new SkiaSharp.SKBitmap(width, height);
        bitmap.Erase(SkiaSharp.SKColors.Blue);
        using var encoded = bitmap.Encode(width > 5000 ? SkiaSharp.SKEncodedImageFormat.Jpeg : SkiaSharp.SKEncodedImageFormat.Png, 85);
        using var stream = encoded.AsStream();
        using var image = SearchResultsView.DecodeImage(stream, 1200, Token);
        Assert.Equal(new Avalonia.PixelSize(expectedWidth, expectedHeight), image.PixelSize);
        Assert.True(image.PixelSize.Width * image.PixelSize.Height <= 4_000_000);
        return true;
    }, Token);

    [Fact]
    [Trait("AC", "AC-V2")]
    public void Preview_SourceColors_RequireContrastOnRenderedPaper()
    {
        var dark = Avalonia.Media.Color.Parse("#1C1C1E");
        Assert.False(SearchResultsView.HasContrast(Avalonia.Media.Colors.Black, dark));
        Assert.False(SearchResultsView.HasContrast(Avalonia.Media.Colors.White, Avalonia.Media.Colors.White));
        Assert.True(SearchResultsView.HasContrast(Avalonia.Media.Colors.White, dark));
    }

    [Fact]
    [Trait("AC", "AC-V3")]
    public async Task Preview_RotatedCrop_OverlapsRasterInk()
    {
        using var data = new TestData();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var path = Path.Combine(data.Path, "Поворот 90.pdf");
        WritePdf(path, 1, true);
        var item = Describe(path, Format.Pdf);
        var preview = Assert.IsType<DocumentPreview>(await DocumentPreview.OpenAsync(item.Document, "Check",
            Passage(Format.Pdf, true, 1) with { Location = new(0, Line.Length, 1, 1, regions: [new(1, 444, 280, 458, 507)]) }, null, stop.Token));
        var page = preview.Render(0, 1540, Token);
        Assert.Equal(770, page.Width);
        Assert.Equal(540, page.Height);
        var glyph = page.Marks.First(m => m.Hit >= 0);
        Assert.InRange(glyph.X, 445, 448);
        Assert.InRange(glyph.Y, 34, 37);
        Assert.True(glyph.Selected);
        Assert.Contains(Enumerable.Range((int)(glyph.Y * 2), (int)(glyph.Height * 2)), y =>
            Enumerable.Range((int)(glyph.X * 2), (int)(glyph.Width * 2))
                .Any(x => page.Pixels[(y * page.PixelWidth + x) * 4] < 100));
        await stop.CancelAsync();
    }

    [Fact]
    [Trait("AC", "AC-V3")]
    public async Task Preview_PdfGlyphs_OverlapRasterInkAtKnownBaseline()
    {
        using var data = new TestData();
        var item = Create(data.Path, Format.Pdf);
        var preview = Assert.IsType<DocumentPreview>(await DocumentPreview.OpenAsync(item.Document, "Check",
            Passage(Format.Pdf, false), Passage(Format.Pdf, true), Token));
        var page = preview.Render(2, 1190, Token);
        var glyph = page.Marks.First(m => m.Hit >= 0);
        Assert.True(glyph.Cited && glyph.Selected);
        Assert.InRange(glyph.X, 54, 58);
        Assert.InRange(page.Height - glyph.Y - glyph.Height, 463, 467);
        double scale = page.PixelWidth / page.Width;
        Assert.Contains(Enumerable.Range((int)(glyph.Y * scale), (int)(glyph.Height * scale)), y =>
            Enumerable.Range((int)(glyph.X * scale), (int)(glyph.Width * scale))
                .Any(x => page.Pixels[(y * page.PixelWidth + x) * 4] < 100));
    }

    [Fact]
    [Trait("AC", "AC-V6")]
    public async Task Preview_CachedSourceChanged_RejectsSameLengthReplacement()
    {
        using var data = new TestData();
        var item = Create(data.Path, Format.Txt);
        var search = new FakeSearch { Respond = (_, _) => Task.FromResult(Success(Passage(Format.Txt, false), NewResult(Note, 1))) };
        using var host = CreateHost(data, new TestDocumentService { Items = [item] }, search);
        await InWindowAsync(host, async (_, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "calibration";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();
            vm.SelectedResult = vm.Results[0];
            await vm.FinishPendingWorkAsync();
            Assert.NotNull(vm.SourcePreview);
            string path = item.Document.FilePath;
            File.WriteAllBytes(path, new byte[item.Document.SizeBytes]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
            vm.SelectedResult = vm.Results[1];
            await vm.FinishPendingWorkAsync();
            Assert.Null(vm.SourcePreview);
            Assert.True(vm.SourceUnavailable);
            Assert.False(vm.SourceFailed);
        });
    }

    [Fact]
    [Trait("AC", "AC-V2")]
    public async Task Preview_BrokenPicture_KeepsOtherWordBlocks()
    {
        using var data = new TestData();
        string path = Create(data.Path, Format.Docx).Document.FilePath;
        using (var document = global::DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(path, true))
        using (var stream = document.MainDocumentPart!.GetPartById("chart").GetStream(FileMode.Create, FileAccess.Write))
            stream.Write([1, 2, 3]);
        var item = Describe(path, Format.Docx);
        var search = new FakeSearch { Respond = (_, _) => Task.FromResult(Success(Passage(Format.Docx, false))) };
        using var host = CreateHost(data, new TestDocumentService { Items = [item] }, search);
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "calibration";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();
            vm.SelectedResult = vm.Results[0];
            var canvas = Find<Canvas>(ResultsView(window), "SourceCanvas");
            await UntilAsync(() => canvas.GetVisualDescendants().OfType<TextBlock>().Any(b => b.Text == vm.Text["BlockFailed"]));
            Assert.False(vm.ShowTextPreview);
            Assert.Equal(Intro, vm.SourcePreview!.Blocks[Prefix + 6].Text);
        });
    }

    [Theory]
    [Trait("AC", "AC-V6")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Preview_UnreadableContent_ShowsSpecificFallback(bool encrypted)
    {
        using var data = new TestData();
        string path = Path.Combine(data.Path, "Источник 02.pdf");
        if (encrypted) File.Copy(Path.Combine(TestData.RepositoryRoot, "tests", "fixtures", "pdf", "password-protected.pdf"), path);
        else File.WriteAllBytes(path, "%PDF-1.4"u8.ToArray());
        var item = Describe(path, Format.Pdf);
        var result = Passage(Format.Pdf, false);
        var search = new FakeSearch { Respond = (_, _) => Task.FromResult(Success(result)) };
        using var host = CreateHost(data, new TestDocumentService { Items = [item] }, search);
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "calibration";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();
            vm.SelectedResult = vm.Results[0];
            await vm.FinishPendingWorkAsync();
            Assert.False(vm.SourceUnavailable);
            Assert.Equal(encrypted, vm.SourceEncrypted);
            Assert.Equal(!encrypted, vm.SourceFailed);
            Assert.True(vm.ShowTextPreview);
            Assert.Same(result, Find<HighlightedText>(ResultsView(window), "PreviewText").Result);
        });
    }

    [Theory]
    [Trait("AC", "AC-V6")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Preview_ChangedOrDeleted_ShowsIndexedTextAndMessage(bool deleted)
    {
        using var data = new TestData();
        var item = Create(data.Path, Format.Txt);
        if (deleted) File.Delete(item.Document.FilePath);
        else File.WriteAllBytes(item.Document.FilePath, new byte[item.Document.SizeBytes]);
        var result = Passage(Format.Txt, false);
        var search = new FakeSearch { Respond = (_, _) => Task.FromResult(Success(result)) };
        using var host = CreateHost(data, new TestDocumentService { Items = [item] }, search);
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "calibration";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();
            vm.SelectedResult = vm.Results[0];
            await vm.FinishPendingWorkAsync();
            Assert.True(vm.SourceUnavailable && vm.ShowTextPreview);
            Assert.Same(result, Find<HighlightedText>(ResultsView(window), "PreviewText").Result);
        });
    }

    [Theory]
    [Trait("AC", "AC-V7")]
    [InlineData(Format.Pdf)]
    [InlineData(Format.Docx)]
    public async Task Preview_LargeSource_MeasuresWarmFrameAndWorkingSet(Format format)
    {
        using var data = new TestData();
        var item = Create(data.Path, format, true);
        var result = NewResult(Line) with
        {
            Location = format == Format.Pdf ? new(0, Line.Length, 1200, 1200, regions: [new(1200, 54, 478, 400, 492)])
                : new(DeepOffset(240) + Title.Length + 1, DeepOffset(240) + Title.Length + 1 + Line.Length)
        };
        var second = NewResult(Note, 1) with
        {
            Location = format == Format.Pdf ? new(0, Note.Length, 1201, 1201, regions: [new(1201, 54, 461, 400, 475)])
                : new(result.Location.CharEnd + 1, result.Location.CharEnd + 1 + Note.Length)
        };
        var search = new FakeSearch { Respond = (_, _) => Task.FromResult(Success(result, second)) };
        using var host = CreateHost(data, new TestDocumentService { Items = [item] }, search);
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "calibration";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();
            var view = ResultsView(window);
            var scroll = Find<ScrollViewer>(view, "SourceScroll");
            long baseline = Environment.WorkingSet;
            long peak = baseline;
            using var sampler = new Timer(_ => Interlocked.Exchange(ref peak, Math.Max(Interlocked.Read(ref peak),
                Environment.WorkingSet)), null, 0, 10);
            async Task<long> ShowAsync(int row)
            {
                var watch = Stopwatch.StartNew();
                vm.SelectedResult = vm.Results[row];
                await UntilAsync(() => vm.SourcePreview?.Selection == vm.Results[row].Result.Location &&
                    view.TargetVisible && scroll.Offset.Y > 0);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                return watch.ElapsedMilliseconds;
            }

            long cold = await ShowAsync(0);
            vm.SelectedResult = null;
            vm.CloseSource();
            await vm.FinishPendingWorkAsync();
            Dispatcher.UIThread.RunJobs();
            long warm = await ShowAsync(0);
            var preview = Assert.IsType<DocumentPreview>(vm.SourcePreview);
            if (format == Format.Pdf) Assert.Equal(1500, preview.Blocks.Count);
            else Assert.Equal(Line, preview.Blocks[preview.Target].Text);
            long repeat = await ShowAsync(1);
            Assert.Same(preview.Blocks, vm.SourcePreview!.Blocks);
            Assert.Same(preview.Matches, vm.SourcePreview.Matches);
            for (int step = 0; step < 12; step++)
            {
                scroll.Offset += new Avalonia.Vector(0, 240);
                await Task.Delay(35, Token);
            }
            Assert.Equal(format == Format.Pdf ? 3000 : 2, (await preview.Matches).Length);
            await sampler.DisposeAsync();
            using var process = Process.GetCurrentProcess();
            Directory.CreateDirectory(Followups);
            await File.WriteAllTextAsync(Path.Combine(Followups, $"{format}-metrics.txt"),
                $"{format} bytes={item.Document.SizeBytes} coldFrameMs={cold} warmFrameMs={warm} repeatFrameMs={repeat} peakWorkingSetBytes={process.PeakWorkingSet64} sampledPeakBytes={peak} baselineBytes={baseline}", Token);
            if (format == Format.Docx) Assert.InRange(item.Document.SizeBytes, 29_000_000L, 34_000_000L);
        });
    }
}
