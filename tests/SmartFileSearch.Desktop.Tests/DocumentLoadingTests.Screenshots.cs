using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using Xunit;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class DocumentLoadingTests
{
    [Fact]
    public async Task Render_SixLoadingStatesInEachLanguageAndTheme_CapturesSkiaFrames()
    {
        using var data = new TestData();
        string readyPath = Path.Combine(data.Path, "Calibration Handbook.pdf");
        string stalePath = Path.Combine(data.Path, "Revised Field Notes.txt");
        string scanPath = Path.Combine(data.Path, "Scanned Appendix.pdf");
        string largePath = Path.Combine(data.Path, "Archive of Inspections.pdf");
        var ready = TestDocumentService.Item(readyPath, indexed: Today);
        var stale = TestDocumentService.Item(stalePath, IndexState.Stale, indexed: Today.AddDays(-1));
        var draft = TestDocumentService.Item(Path.Combine(data.Path, "Inspection Checklist.txt"), indexed: Today.AddDays(-3));
        var source = new TestDocumentService { Items = [ready, stale, draft] };
        var clock = new ScreenshotClock();
        using var host = CreateHost(data, source, clock: clock);
        await File.WriteAllTextAsync(readyPath, "Synthetic screenshot input.", Token);
        string directory = Path.Combine(TestData.RepositoryRoot, "artifacts", "t16-screenshots");
        Directory.CreateDirectory(directory);

        await InWindowAsync(host, async (window, vm) =>
        {
            var drag = await TransferAsync(window, readyPath);
            foreach (var (theme, themeName) in new[] { (AppTheme.Light, "light"), (AppTheme.Dark, "dark") })
            {
                vm.SetThemeCommand.Execute(theme);
                foreach (var (language, languageName) in new[] { (AppLanguage.Ru, "ru"), (AppLanguage.En, "en") })
                {
                    vm.SetLanguageCommand.Execute(language);
                    vm.OpenStartCommand.Execute(null);
                    RaiseDrag(window, DragDrop.DragEnterEvent, drag);
                    Assert.True(vm.IsDraggingFiles);
                    Capture("start-drag");
                    RaiseDrag(window, DragDrop.DragLeaveEvent, drag);

                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    source.Inspection = new(1234567, false, 32L << 20);
                    source.Build = async (_, _, progress, token) =>
                    {
                        var update = PageProgress();
                        progress!.Report(update);
                        await release.Task.WaitAsync(token);
                        return new(IndexingStatus.Indexed, ready.Document, update.Warnings);
                    };
                    var indexing = vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { readyPath });
                    try
                    {
                        await UntilAsync(() => vm.ProgressDisplay?.Fraction == 0.46);
                        clock.Advance(TimeSpan.FromSeconds(42));
                        await UntilAsync(() => vm.ProgressDisplay?.Time.Contains("0:42", StringComparison.Ordinal) == true);
                        Assert.True(vm.ShowProgress);
                        Assert.NotNull(vm.ProgressDisplay?.Warning);
                        Capture("indexing");
                    }
                    finally
                    {
                        release.TrySetResult();
                        await indexing;
                    }
                    Assert.True(vm.ShowCard);
                    Assert.NotNull(vm.Card?.Warning);
                    Capture("ready-warning");

                    vm.SelectedDocument = vm.VisibleDocuments.Single(row => row.Id == stale.Document.DocumentId);
                    Assert.True(vm.Card?.ShowWarningAction);
                    Capture("stale");

                    source.Inspection = new(640L << 20, true, 1280L << 20);
                    var confirm = vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { largePath });
                    await UntilAsync(() => vm.HasDocumentConfirmation);
                    Capture("large-file");
                    vm.RejectDocumentConfirmationCommand.Execute(null);
                    await confirm;

                    source.Inspection = new(9L << 20, false, 32L << 20);
                    source.Build = (_, _, _, _) => Task.FromResult(new IndexingOutcome(IndexingStatus.Failed,
                        null, [], DocumentErrorCode.NoTextLayer));
                    await vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { scanPath });
                    Assert.True(vm.HasDocumentNotice);
                    Capture("no-text-layer");

                    void Capture(string state)
                    {
                        Dispatcher.UIThread.RunJobs();
                        using var frame = window.CaptureRenderedFrame();
                        Assert.NotNull(frame);
                        Assert.Equal(new PixelSize(1280, 800), frame.PixelSize);
                        frame.Save(Path.Combine(directory, $"{state}-{themeName}-{languageName}.png"), PngBitmapEncoderOptions.Default);
                    }
                }
            }
        });
    }

    private sealed class ScreenshotClock : TimeProvider
    {
        private TimeSpan _elapsed;
        public override DateTimeOffset GetUtcNow() => Today.Add(_elapsed);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsed.Ticks;
        public void Advance(TimeSpan elapsed) => _elapsed += elapsed;
    }
}
