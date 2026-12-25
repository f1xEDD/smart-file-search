using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using SmartFileSearch.Core.Documents;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Errors;
using Xunit;
using static SmartFileSearch.Desktop.Tests.HeadlessFixture;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class DocumentLoadingTests
{
    private static readonly string[] CancelPaths = new[] { "План работ.txt", "Справочник.pdf", "Приложение.md", "Архив.zip" };
    private static readonly string[] SemanticPaths = new[] { "first.txt", "second.txt" };
    private static readonly string[] LargePaths = new[] { "small.txt", "one.pdf", "two.pdf" };
    [Fact]
    public async Task Batch_MixedPicker_ContinuesInOrderAndLogsOnlyCodes()
    {
        using var data = new TestData();
        string FilePath(string name) => Path.Combine(data.Path, name);
        var ready = TestDocumentService.Item(FilePath("ready.txt"));
        var changed = TestDocumentService.Item(FilePath("changed.txt"));
        var folder = Directory.CreateDirectory(FilePath("folder")).FullName;
        var picker = new TestDocumentPicker
        {
            Paths = [folder, FilePath("archive.zip"), ready.Document.FilePath, FilePath("broken.docx"),
                FilePath("scan.pdf"), FilePath("private.txt"), changed.Document.FilePath,
                FilePath("next.md"), changed.Document.FilePath]
        };
        var calls = new List<string>();
        var source = new TestDocumentService
        {
            Items = [ready, changed],
            Inspect = path => path == ready.Document.FilePath
                ? new(ready.Document.SizeBytes, true, 123) { LastWriteUtc = ready.Document.LastWriteUtc }
                : new(42, false, 128) { IsDirectory = path == folder },
            Build = (path, _, _, _) =>
            {
                calls.Add(Path.GetFileName(path));
                return Task.FromResult<IndexingOutcome>(Path.GetFileName(path) switch
                {
                    "broken.docx" => new(IndexingStatus.Failed, null, [], DocumentErrorCode.CorruptedDocument),
                    "scan.pdf" => new(IndexingStatus.Failed, null, [], DocumentErrorCode.NoTextLayer),
                    "private.txt" => throw new UnauthorizedAccessException(path),
                    "changed.txt" => new(IndexingStatus.Indexed, changed.Document, []),
                    _ => new(IndexingStatus.Indexed, TestDocumentService.Item(path).Document, [])
                });
            }
        };
        using var host = CreateHost(data, source, picker);
        await InWindowAsync(host, async (_, vm) =>
        {
            using var log = new StringWriter();
            using var listener = new TextWriterTraceListener(log);
            Trace.Listeners.Add(listener);
            try
            {
                await vm.ChooseFileCommand.ExecuteAsync(null).WaitAsync(WaitTimeout, Token);
            }
            finally
            {
                Trace.Listeners.Remove(listener);
            }
            Assert.Equal(["broken.docx", "scan.pdf", "private.txt", "changed.txt", "next.md"], calls);
            Assert.Equal(changed.Document.DocumentId, vm.SelectedDocument?.Id);
            Assert.Equal("Added 2, skipped 6", vm.BatchSummary?.Title);
            var lines = vm.BatchSummary!.Details!.Split(Environment.NewLine);
            Assert.Equal(6, lines.Length);
            Assert.StartsWith("folder — ", lines[0]);
            Assert.StartsWith("archive.zip — ", lines[1]);
            Assert.StartsWith("ready.txt — ", lines[2]);
            Assert.Equal("broken.docx — " + vm.Text["CorruptedDocumentTitle"], lines[3]);
            Assert.Equal("scan.pdf — " + vm.Text["NoTextLayerTitle"], lines[4]);
            Assert.Equal("private.txt — " + vm.Text["SourceUnavailableTitle"], lines[5]);
            Assert.Contains("reason=NoTextLayer count=1", log.ToString());
            Assert.DoesNotContain(data.Path, log.ToString());
            foreach (var path in picker.Paths)
                Assert.DoesNotContain(Path.GetFileName(path)!, log.ToString());
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Batch_LargeDocuments_ConfirmsOnceBeforeOpening(bool accept)
    {
        using var data = new TestData();
        var source = new TestDocumentService
        {
            Inspect = path => new(42, path.EndsWith(".pdf", StringComparison.Ordinal), 1L << 30)
        };
        using var host = CreateHost(data, source);
        await InWindowAsync(host, async (_, vm) =>
        {
            var work = vm.OpenDroppedFilesCommand.ExecuteAsync(LargePaths);
            await UntilAsync(() => vm.HasDocumentConfirmation);
            Assert.Equal(0, source.Opens);
            Assert.Contains("2.0 GB", vm.Confirmation!.Description);
            Assert.Equal("Add all", vm.Confirmation.Action);
            Assert.Equal("Skip large files", vm.Confirmation.Reject);
            (accept ? vm.AcceptDocumentConfirmationCommand : vm.RejectDocumentConfirmationCommand).Execute(null);
            await work.WaitAsync(WaitTimeout, Token);
            Assert.Equal(accept ? 3 : 1, source.Opens);
            Assert.Equal(accept ? "Added 3, skipped 0" : "Added 1, skipped 2", vm.BatchSummary?.Title);
            Assert.Equal("small.txt", vm.SelectedDocument?.Name);
        });
    }

    [Fact]
    public async Task Batch_OverLimit_OnlyFirstHundredDistinctPathsAreInspected()
    {
        using var data = new TestData();
        var inspected = new List<string>();
        var source = new TestDocumentService
        {
            Inspect = path =>
            {
                inspected.Add(path);
                return new(0, false, 0, DocumentErrorCode.SourceUnavailable);
            }
        };
        using var host = CreateHost(data, source);
        await InWindowAsync(host, async (_, vm) =>
        {
            var paths = Enumerable.Range(1, 102).Select(i => $"{i}.txt").ToArray();
            var work = vm.OpenDroppedFilesCommand.ExecuteAsync(paths.Prepend("1.txt").ToArray());
            Assert.Contains("Skipped 2", vm.BatchLimitMessage);
            await work;
            Assert.Null(vm.BatchLimitMessage);
            Assert.Equal(paths.Take(100), inspected);
            Assert.Equal("Added 0, skipped 102", vm.BatchSummary?.Title);
            Assert.Contains("Skipped 2", vm.BatchSummary!.Limit);
            Assert.True(vm.ShowDocument);
            Assert.Equal(0, source.Opens);
        });
    }

    [Theory]
    [InlineData(CpuIndexing.Ask)]
    [InlineData(CpuIndexing.Build)]
    [InlineData(CpuIndexing.Never)]
    public async Task Batch_SemanticQueue_UsesOneCpuDecision(CpuIndexing mode)
    {
        using var data = new TestData();
        var source = new TestDocumentService();
        var permissions = new List<bool>();
        source.BuildSemantic = (_, _) =>
        {
            permissions.Add(source.CpuAllowed == true);
            return Task.FromResult<SemanticIndexOutcome?>(new(false, TimeSpan.Zero, 0, 0)
                { NeedsCpuApproval = source.CpuAllowed != true });
        };
        using var host = CreateHost(data, source);
        await InWindowAsync(host, async (_, vm) =>
        {
            vm.SetCpuIndexingCommand.Execute(mode);
            await vm.OpenDroppedFilesCommand.ExecuteAsync(SemanticPaths);
            await vm.FinishPendingWorkAsync();
            Assert.Equal([mode == CpuIndexing.Build, mode == CpuIndexing.Build], permissions);
            Assert.Equal(mode == CpuIndexing.Ask, vm.ShowCpuPrompt);
            if (mode == CpuIndexing.Ask)
            {
                Assert.Contains("(2)", vm.CpuPromptText);
                vm.ApproveCpuCommand.Execute(null);
                await vm.FinishPendingWorkAsync();
                Assert.Equal([false, false, true, true], permissions);
                Assert.False(vm.ShowCpuPrompt);
            }
        });
    }

    [Fact]
    public async Task Batch_CancelSecond_StopsQueueAndRendersProgressAndSummary()
    {
        using var data = new TestData();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new TestDocumentService
        {
            Build = async (path, _, progress, token) =>
            {
                if (path == "Справочник.pdf")
                {
                    progress!.Report(PageProgress() with { Warnings = [] });
                    entered.SetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
                return new(IndexingStatus.Indexed, TestDocumentService.Item(path).Document, []);
            }
        };
        using var host = CreateHost(data, source);
        await InWindowAsync(host, async (window, vm) =>
        {
            var work = vm.OpenDroppedFilesCommand.ExecuteAsync(CancelPaths);
            await entered.Task.WaitAsync(WaitTimeout, Token);
            await UntilAsync(() => vm.ProgressDisplay?.Fraction == 0.46);
            Assert.Equal("Document 2 of 3 · Справочник.pdf", vm.IndexingHeading);
            Assert.Contains(vm.VisibleDocuments, row => row.Name == "План работ.txt");
            Assert.False(vm.ChooseFileCommand.CanExecute(null));
            var transfer = await TransferAsync(window, await WriteSourceAsync(data, "other.txt"));
            Assert.False(RaiseDrag(window, DragDrop.DropEvent, transfer).Handled);
            Assert.Equal(2, source.Opens);
            vm.SetLanguageCommand.Execute(AppLanguage.Ru);
            Assert.Equal("Документ 2 из 3 · Справочник.pdf", vm.IndexingHeading);
            Assert.Equal(vm.Text["BatchCancelNote"], vm.CancelIndexingNote);
            Capture("progress");
            vm.CancelIndexingCommand.Execute(null);
            await work.WaitAsync(WaitTimeout, Token);
            Assert.True(vm.ChooseFileCommand.CanExecute(null));
            Assert.Equal(2, source.Opens);
            Assert.Equal("План работ.txt", vm.SelectedDocument?.Name);
            Assert.Equal("Добавлено 1, пропущено 3", vm.BatchSummary?.Title);
            Assert.Contains("Приложение.md — Индексация отменена", vm.BatchSummary!.Details);
            var details = window.GetVisualDescendants().OfType<Expander>().Single(control => control.Name == "BatchDetails");
            details.IsExpanded = true;
            await Task.Delay(300, Token);
            Capture("summary");
            var close = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "DismissBatchSummary");
            Click(window, close);
            Assert.Null(vm.BatchSummary);
            Assert.Equal("План работ.txt", vm.SelectedDocument?.Name);

            void Capture(string state)
            {
                var directory = Directory.CreateDirectory(Path.Combine(TestData.RepositoryRoot, "artifacts", "t28", "screenshots"));
                foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
                {
                    vm.SetThemeCommand.Execute(theme);
                    Dispatcher.UIThread.RunJobs();
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    Assert.Equal(new PixelSize(1280, 800), frame.PixelSize);
                    frame.Save(Path.Combine(directory.FullName, $"{state}-{theme}-ru.png"), PngBitmapEncoderOptions.Default);
                }
            }
        });
    }

    [Fact]
    public async Task Batch_DuplicatePickerPaths_UsesSingleFileFlow()
    {
        using var data = new TestData();
        var source = new TestDocumentService();
        var picker = new TestDocumentPicker { Paths = [null] };
        using var host = CreateHost(data, source, picker);
        await InWindowAsync(host, async (_, vm) =>
        {
            await vm.ChooseFileCommand.ExecuteAsync(null);
            Assert.Null(vm.Notice);
            picker.Paths = ["one.txt", OperatingSystem.IsWindows() ? "ONE.TXT" : "one.txt"];
            await vm.ChooseFileCommand.ExecuteAsync(null);
            Assert.Equal(1, source.Opens);
            Assert.Equal("one.txt", vm.SelectedDocument?.Name);
            Assert.Null(vm.BatchSummary);
            picker.Paths = ["noextension", "text.LOG"];
            await vm.ChooseFileCommand.ExecuteAsync(null);
            Assert.Equal(3, source.Opens);
        });
    }

    [Fact]
    public async Task Batch_EscapeLargeConfirmation_CancelsEntireBatch()
    {
        using var data = new TestData();
        var source = new TestDocumentService { Inspect = path => new(42, path != "small.txt", 1L << 20) };
        using var host = CreateHost(data, source);
        await InWindowAsync(host, async (window, vm) =>
        {
            var work = vm.OpenDroppedFilesCommand.ExecuteAsync(LargePaths);
            await UntilAsync(() => vm.HasDocumentConfirmation);
            Assert.Contains("2.0 MB", vm.Confirmation!.Description);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            await work.WaitAsync(WaitTimeout, Token);
            Assert.Equal(0, source.Opens);
            Assert.Null(vm.BatchSummary);
            Assert.False(vm.HasDocumentConfirmation);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Batch_SelectOtherDocument_KeepsSelectionAndCanCancel(bool escape)
    {
        using var data = new TestData();
        var other = TestDocumentService.Item("other.txt");
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new TestDocumentService
        {
            Items = [other],
            Build = async (path, _, _, token) =>
            {
                if (path == SemanticPaths[0]) await resume.Task.WaitAsync(token);
                else await Task.Delay(Timeout.Infinite, token);
                return new(IndexingStatus.Indexed, TestDocumentService.Item(path).Document, []);
            }
        };
        using var host = CreateHost(data, source);
        await InWindowAsync(host, async (window, vm) =>
        {
            var work = vm.OpenDroppedFilesCommand.ExecuteAsync(SemanticPaths);
            await UntilAsync(() => vm.ShowProgress);
            vm.SelectedDocument = vm.VisibleDocuments.Single(row => row.Id == other.Document.DocumentId);
            resume.SetResult();
            await UntilAsync(() => source.Opens == 2);
            Assert.Equal(other.Document.DocumentId, vm.SelectedDocument?.Id);
            var cancel = Find<Button>(window, "CancelBatch");
            Assert.True(cancel.IsEffectivelyVisible && cancel.IsEnabled);
            if (escape) window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            else Click(window, cancel);
            await work.WaitAsync(WaitTimeout, Token);
            await vm.FinishPendingWorkAsync().WaitAsync(WaitTimeout, Token);
            Assert.Equal("Added 1, skipped 1", vm.BatchSummary?.Title);
            Assert.Equal(vm.SelectedDocument?.Id, source.LastSemanticId);
            Assert.NotNull(source.LastSemanticId);
        });
    }

    [Fact]
    public async Task Batch_SecondSemanticBuild_ShowsProgressOnlyOnItsCard()
    {
        using var data = new TestData();
        int calls = 0;
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new TestDocumentService
        {
            BuildSemantic = async (progress, token) =>
            {
                if (++calls == 2)
                {
                    progress!.Report(new(IndexingStage.Indexing, 0.4) { IsSemantic = true });
                    await resume.Task.WaitAsync(token);
                }
                return null;
            }
        };
        using var host = CreateHost(data, source);
        await InWindowAsync(host, async (_, vm) =>
        {
            await vm.OpenDroppedFilesCommand.ExecuteAsync(SemanticPaths);
            await UntilAsync(() => calls == 2);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.ShowSemanticIndexProgress);
            vm.SelectedDocument = vm.VisibleDocuments.Single(row => row.Name == SemanticPaths[1]);
            await UntilAsync(() => vm.ShowSemanticIndexProgress);
            Assert.Equal(source.LastSemanticId, vm.SelectedDocument?.Id);
            resume.SetResult();
            await vm.FinishPendingWorkAsync().WaitAsync(WaitTimeout, Token);
            Assert.Equal(2, calls);
            Assert.False(vm.ShowSemanticIndexProgress);
        });
    }
}
