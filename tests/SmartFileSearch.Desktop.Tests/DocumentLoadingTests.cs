using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Desktop.Resources;
using Xunit;
using Progress = SmartFileSearch.Application.Indexing.IndexingProgress;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class DocumentLoadingTests(HeadlessFixture fixture)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static readonly DateTimeOffset Today = new(2026, 6, 10, 15, 7, 0, TimeSpan.Zero);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Open_ButtonsShortcutAndDrop_UseOneDocumentAndKeepStateOnPickerCancel()
    {
        using var data = new TestData();
        var picker = new TestDocumentPicker();
        var source = new TestDocumentService();
        using var host = CreateHost(data, source, picker);
        string first = await WriteSourceAsync(data, "First.txt");
        string second = await WriteSourceAsync(data, "Second.txt");

        await InWindowAsync(host, async (window, vm) =>
        {
            var add = Find<Button>(window, "AddDocument");
            Assert.Equal("New document", ToolTip.GetTip(add));
            Assert.Equal("New document", AutomationProperties.GetName(add));
            Click(window, Find<Button>(window, "ChooseFile"));
            await vm.FinishPendingWorkAsync();
            Assert.Equal(1, picker.Calls);
            Assert.Equal(0, source.Opens);
            Assert.True(vm.ShowStart);

            picker.Path = first;
            var modifier = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            window.KeyPress(Key.O, modifier, PhysicalKey.O, null);
            await vm.FinishPendingWorkAsync();
            Assert.Equal(2, picker.Calls);
            Assert.Equal("First.txt", vm.SelectedDocument?.Name);

            picker.Path = null;
            Click(window, add);
            await vm.FinishPendingWorkAsync();
            Assert.Equal(3, picker.Calls);
            Assert.Equal(1, source.Opens);
            Assert.Equal("First.txt", vm.SelectedDocument?.Name);

            var multiple = await TransferAsync(window, first, second);
            RaiseDrag(window, DragDrop.DragEnterEvent, multiple);
            Assert.True(vm.IsDraggingFiles);
            RaiseDrag(window, DragDrop.DragLeaveEvent, multiple);
            Assert.False(vm.IsDraggingFiles);
            RaiseDrag(window, DragDrop.DropEvent, multiple);
            Assert.Equal("Drop one file", vm.Notice?.Title);
            Assert.Equal(1, source.Opens);

            vm.OpenStartCommand.Execute(null);
            var folder = await window.StorageProvider.TryGetFolderFromPathAsync(new Uri(data.Path));
            var folderDrop = new DataTransfer();
            folderDrop.Add(DataTransferItem.CreateFile(Assert.IsAssignableFrom<IStorageFolder>(folder)));
            RaiseDrag(window, DragDrop.DropEvent, folderDrop);
            Assert.Equal("Drop one file", vm.Notice?.Title);
            vm.OpenStartCommand.Execute(null);
            await vm.OpenDroppedFilesCommand.ExecuteAsync(new string?[] { null });
            Assert.Equal("Drop one file", vm.Notice?.Title);
            Assert.Equal(1, source.Opens);

            var single = await TransferAsync(window, second);
            Assert.Equal(DragDropEffects.Copy, RaiseDrag(window, DragDrop.DragOverEvent, single).DragEffects);
            RaiseDrag(window, DragDrop.DropEvent, single);
            await vm.FinishPendingWorkAsync();
            Assert.False(vm.IsDraggingFiles);
            Assert.Equal(2, source.Opens);
            Assert.Equal("Second.txt", vm.SelectedDocument?.Name);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_UnchangedLargeReadyDocument_ConfirmsOnlyWhenForced(bool force)
    {
        using var data = new TestData();
        string path = Path.Combine(data.Path, "Handbook.pdf");
        var item = TestDocumentService.Item(path, written: Today);
        item = item with { Document = item.Document with { SizeBytes = 768L << 20 } };
        var source = new TestDocumentService
        {
            Items = [item],
            Inspection = new(item.Document.SizeBytes, true, 1536L << 20) { LastWriteUtc = Today },
            Build = (_, request, _, _) => Task.FromResult(new IndexingOutcome(
                request.Force ? IndexingStatus.Indexed : IndexingStatus.Reused, item.Document, []))
        };
        using var host = CreateHost(data, source);

        await InWindowAsync(host, async (_, vm) =>
        {
            vm.SelectedDocument = Assert.Single(vm.VisibleDocuments);
            var open = force ? vm.ReindexCommand.ExecuteAsync(null) : vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { path });
            if (force)
            {
                await UntilAsync(() => vm.HasDocumentConfirmation);
                Assert.Equal(0, source.Opens);
                vm.AcceptDocumentConfirmationCommand.Execute(null);
            }

            await open.WaitAsync(Deadline, Token);
            Assert.False(vm.HasDocumentConfirmation);
            Assert.Equal(1, source.Opens);
            Assert.Equal(force, source.LastRequest?.Force);
            Assert.Equal(force ? IndexingStatus.Indexed : IndexingStatus.Reused, vm.LastIndexingStatus);
        });
    }

    [Fact]
    public async Task Open_WhilePickerOrDeleteIsRunning_IgnoresRequestsSilently()
    {
        using var data = new TestData();
        string path = Path.Combine(data.Path, "Ready.txt");
        var item = TestDocumentService.Item(path);
        var pickerClosed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleteFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var picker = new TestDocumentPicker { Pick = token => pickerClosed.Task.WaitAsync(token) };
        var source = new TestDocumentService
        {
            Items = [item],
            Delete = token =>
            {
                deleteStarted.SetResult();
                return deleteFinished.Task.WaitAsync(token);
            }
        };
        using var host = CreateHost(data, source, picker);

        await InWindowAsync(host, async (_, vm) =>
        {
            vm.SelectedDocument = Assert.Single(vm.VisibleDocuments);
            var pick = vm.ChooseFileCommand.ExecuteAsync(null);
            await CheckBusyAsync();
            pickerClosed.SetResult(null);
            await pick;

            var delete = vm.DeleteIndexCommand.ExecuteAsync(null);
            vm.AcceptDocumentConfirmationCommand.Execute(null);
            await deleteStarted.Task.WaitAsync(Deadline, Token);
            await CheckBusyAsync();
            deleteFinished.SetResult();
            await delete;
            Assert.Equal(1, source.Deletes);

            async Task CheckBusyAsync()
            {
                await vm.ChooseFileCommand.ExecuteAsync(null);
                await vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { path });
                await vm.OpenDroppedFilesCommand.ExecuteAsync(new string?[] { null });
                Assert.Null(vm.Notice);
                Assert.Equal(1, picker.Calls);
                Assert.Equal(0, source.Opens);
                Assert.Equal(item.Document.DocumentId, vm.SelectedDocument?.Id);
            }
        });
    }

    [Fact]
    public async Task Open_LargeFile_ShowsSizeBeforeIndexingAndHonorsBothActions()
    {
        using var data = new TestData();
        var source = new TestDocumentService { Inspection = new(768L << 20, true, 1536L << 20) };
        var picker = new TestDocumentPicker { Path = Path.Combine(data.Path, "Handbook.pdf") };
        using var host = CreateHost(data, source, picker);

        await InWindowAsync(host, async (window, vm) =>
        {
            var open = vm.ChooseFileCommand.ExecuteAsync(null);
            await UntilAsync(() => vm.HasDocumentConfirmation);
            Assert.Equal(0, source.Opens);
            Assert.Contains("768.0 MB", vm.Confirmation!.Description, StringComparison.Ordinal);
            Assert.Contains("1.5 GB", vm.Confirmation.Description, StringComparison.Ordinal);
            Dispatcher.UIThread.RunJobs();
            var cancel = Find<Button>(window, "RejectDocumentConfirmation");
            Assert.True(cancel.IsFocused);
            Assert.False(Find<Button>(window, "AddDocument").IsEffectivelyEnabled);
            Click(window, cancel);
            await open;
            Assert.Equal(0, source.Opens);
            Assert.True(vm.ShowStart);

            open = vm.ChooseFileCommand.ExecuteAsync(null);
            await UntilAsync(() => vm.HasDocumentConfirmation);
            Click(window, Find<Button>(window, "AcceptDocumentConfirmation"));
            await open;
            Assert.Equal(1, source.Opens);
            Assert.Equal("Handbook.pdf", vm.SelectedDocument?.Name);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-15")]
    public async Task Cancel_IndexingButtonOrEscape_StopsWithinTwoSecondsAndKeepsPreviousCard(bool escape)
    {
        using var data = new TestData();
        var previous = TestDocumentService.Item(Path.Combine(data.Path, "Previous.pdf"), indexed: Today);
        var source = new TestDocumentService { Items = [previous] };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Build = async (_, _, progress, token) =>
        {
            progress!.Report(PageProgress());
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new UnreachableException();
        };
        using var host = CreateHost(data, source);

        await InWindowAsync(host, async (window, vm) =>
        {
            vm.SelectedDocument = Assert.Single(vm.VisibleDocuments);
            var reindex = vm.ReindexCommand.ExecuteAsync(null);
            await started.Task.WaitAsync(Deadline, Token);
            await UntilAsync(() => vm.ProgressDisplay?.Counter == "p. 712 of 1,540");
            var documentPage = Find<DocumentView>(window, "DocumentPage");
            Assert.Equal("p. 712 of 1,540", Find<TextBlock>(documentPage, "IndexingCounter").Text);
            Assert.Equal("Indexing… 46 %", vm.SelectedDocument?.Subtitle);
            var display = Assert.IsType<IndexingDisplay>(vm.ProgressDisplay);
            Assert.Equal("Text", display.Stage);
            Assert.Equal("Pages: 1,540", display.Pages);
            Assert.Equal([true, true, false, false, false], display.Segments.Select(segment => segment.IsReached));
            Assert.Equal("Text", Assert.Single(display.Segments, segment => segment.IsCurrent).Label);
            Assert.Contains("3, 15", display.Warning, StringComparison.Ordinal);
            Assert.True(source.LastRequest?.Force);

            await vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { Path.Combine(data.Path, "Another.txt") });
            Assert.Equal("A document is already being indexed", vm.Notice?.Title);
            Assert.Equal(1, source.Opens);
            var stopwatch = Stopwatch.StartNew();
            if (escape)
            {
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            }
            else
            {
                Click(window, Find<Button>(documentPage, "CancelIndexing"));
            }
            await reindex.WaitAsync(TimeSpan.FromSeconds(2), Token);

            Assert.True(stopwatch.Elapsed <= TimeSpan.FromSeconds(2));
            Assert.Equal(IndexingStatus.Cancelled, vm.LastIndexingStatus);
            Assert.Equal(previous.Document, vm.SelectedDocument?.Item?.Document);
            Assert.True(vm.ShowCard);
            Assert.Equal("Indexing cancelled", vm.Notice?.Title);
        });
    }

    [Theory]
    [InlineData(4.9, 0.46, false)]
    [InlineData(5, 0.049, false)]
    [InlineData(5, 0.05, true)]
    public void FormatProgress_BothEtaThresholdsAreRequired(double elapsed, double fraction, bool showRemaining)
    {
        var display = IndexingDisplay.Create(PageProgress() with { Fraction = fraction }, 1540,
            TimeSpan.FromSeconds(elapsed), new LocalizedText(AppLanguage.En));
        Assert.Equal(showRemaining, display.Time.Contains("remaining", StringComparison.Ordinal));
        if (showRemaining)
        {
            Assert.Equal("Elapsed 0:05 · About 1:35 remaining", display.Time);
        }
    }

    [Fact]
    [Trait("AC", "AC-14")]
    public async Task Index_StreamingUpdates_AllowsTypingAndNavigationAndLimitsDispatcherLatency()
    {
        using var data = new TestData();
        var source = new TestDocumentService { Items = [TestDocumentService.Item(Path.Combine(data.Path, "Previous.txt"))] };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reports = 0;
        source.Build = async (path, _, progress, token) =>
        {
            Assert.False(Dispatcher.UIThread.CheckAccess());
            started.SetResult();
            while (!release.Task.IsCompleted)
            {
                progress!.Report(PageProgress() with { ProcessedUnits = ++reports % 1540 });
                await Task.Delay(2, token);
            }

            return new(IndexingStatus.Indexed, TestDocumentService.Item(path).Document, []);
        };
        using var host = CreateHost(data, source);

        await InWindowAsync(host, async (window, vm) =>
        {
            vm.SelectedDocument = Assert.Single(vm.VisibleDocuments);
            Dispatcher.UIThread.RunJobs();
            vm.OpenSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.True(vm.ShowCard);
            Dispatcher.UIThread.RunJobs();

            var updates = new List<long>();
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(vm.ProgressDisplay) && vm.ProgressDisplay is not null)
                {
                    updates.Add(Stopwatch.GetTimestamp());
                }
            };
            var indexing = vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { Path.Combine(data.Path, "Active.pdf") });
            try
            {
                await started.Task.WaitAsync(Deadline, Token);
                var filter = Find<TextBox>(window, "DocumentFilter");
                await UntilAsync(() => vm.ProgressDisplay?.Counter is not null);
                var probe = Task.Run(async () =>
                {
                    var latencies = new List<double>();
                    for (int i = 0; i < 45; i++)
                    {
                        long posted = Stopwatch.GetTimestamp();
                        double delay = await Dispatcher.UIThread.InvokeAsync(() => Stopwatch.GetElapsedTime(posted).TotalMilliseconds);
                        latencies.Add(delay);
                        await Task.Delay(23, Token);
                    }
                    return latencies;
                }, Token);

                Assert.InRange((await probe.WaitAsync(Deadline, Token)).Max(), 0, 100);
                Assert.True(updates.Count >= 5);
                Assert.All(updates, timestamp => Assert.InRange(updates.Count(other => other >= timestamp &&
                    Stopwatch.GetElapsedTime(timestamp, other) < TimeSpan.FromSeconds(1)), 1, 10));

                Assert.True(filter.Focus(NavigationMethod.Tab));
                window.KeyTextInput("Previous");
                Assert.Equal("Previous", vm.Filter);
                vm.SelectedDocument = Assert.Single(vm.VisibleDocuments);
                Assert.True(vm.ShowCard);
                vm.OpenSettingsCommand.Execute(null);
                Assert.True(vm.ShowSettings);
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Assert.True(vm.ShowCard);
                vm.Filter = "";
                vm.SelectedDocument = vm.VisibleDocuments.Single(row => row.Name == "Active.pdf");
                Assert.True(vm.ShowProgress);
                Assert.False(indexing.IsCompleted);
            }
            finally
            {
                release.TrySetResult();
                await indexing;
            }
            Assert.True(reports > 50);
            Assert.Equal("Active.pdf", vm.SelectedDocument?.Name);
        });
    }

    [Fact]
    public async Task Close_DuringIndexing_CancelsAndWaitsForCleanup()
    {
        using var data = new TestData();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new TestDocumentService
        {
            Build = async (_, _, _, token) =>
            {
                started.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    cancelled.SetResult();
                    await cleanup.Task;
                    throw;
                }
                throw new UnreachableException();
            }
        };
        using var host = CreateHost(data, source);

        await InWindowAsync(host, async (window, vm) =>
        {
            var indexing = vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { Path.Combine(data.Path, "Active.txt") });
            await started.Task.WaitAsync(Deadline, Token);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            try
            {
                window.Close();
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), Token);
                Assert.True(window.IsVisible);
                Assert.False(window.IsEnabled);
                Assert.False(closed.Task.IsCompleted);
            }
            finally
            {
                cleanup.TrySetResult();
            }
            await indexing;
            await closed.Task.WaitAsync(Deadline, Token);
        });
    }

    [Fact]
    [Trait("AC", "AC-25")]
    public async Task Open_EveryError_RendersLocalizedTitleAndTextAndAtMostOneAction()
    {
        using var data = new TestData();
        var source = new TestDocumentService();
        using var host = CreateHost(data, source);
        string path = Path.Combine(data.Path, "Sample.pdf");
        await InWindowAsync(host, async (window, vm) =>
        {
            var page = Find<DocumentView>(window, "DocumentPage");
            var noticeView = Find<Border>(page, "DocumentNotice");
            foreach (var error in Enum.GetValues<DocumentErrorCode>())
            {
                source.Build = (_, _, _, _) => Task.FromResult(new IndexingOutcome(IndexingStatus.Failed, null,
                    [], error, "Synthetic internal error text") { RequiredBytes = 2L << 30 });
                vm.SetLanguageCommand.Execute(AppLanguage.En);
                await vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { path });
                var english = Assert.IsType<DocumentNotice>(vm.Notice);
                CheckNotice(english);
                vm.SetLanguageCommand.Execute(AppLanguage.Ru);
                var russian = Assert.IsType<DocumentNotice>(vm.Notice);
                Assert.NotEqual(english.Title, russian.Title);
                Assert.NotEqual(english.Description, russian.Description);
                CheckNotice(russian);
                if (error == DocumentErrorCode.InsufficientDiskSpace)
                {
                    Assert.Contains("2.0 GB", english.Description, StringComparison.Ordinal);
                    Assert.Contains("2,0 ГБ", russian.Description, StringComparison.Ordinal);
                }
                if (error == DocumentErrorCode.IndexLocked)
                {
                    Assert.Equal("The document is being indexed by another process. Try again later.", english.Description);
                    Assert.Equal("Документ индексируется другим процессом. Повторите позже.", russian.Description);
                    Assert.Null(english.Action);
                    Assert.Null(russian.Action);
                }
            }
            Assert.Empty(source.Items);

            void CheckNotice(DocumentNotice notice)
            {
                Dispatcher.UIThread.RunJobs();
                Assert.True(noticeView.IsEffectivelyVisible);
                var text = noticeView.GetVisualDescendants().OfType<TextBlock>().Where(block => block.IsEffectivelyVisible).ToArray();
                Assert.Contains(text, block => block.Text == notice.Title && !string.IsNullOrWhiteSpace(block.Text));
                Assert.Contains(text, block => block.Text == notice.Description && !string.IsNullOrWhiteSpace(block.Text));
                Assert.DoesNotContain("Synthetic internal error text", notice.Description, StringComparison.Ordinal);
                Assert.InRange(noticeView.GetVisualDescendants().OfType<Button>().Count(button => button.IsEffectivelyVisible), 0, 1);
            }
        });
    }

    [Fact]
    [Trait("AC", "AC-27")]
    public async Task Select_RecentStaleMissingAndInterruptedEntries_ShowsCardAndDeleteRequiresConfirmation()
    {
        using var data = new TestData();
        var missing = TestDocumentService.Item(Path.Combine(data.Path, "Missing.txt"), sourceExists: false, indexed: Today.AddDays(-3));
        var old = TestDocumentService.Item(Path.Combine(data.Path, "Stale.txt"), IndexState.Stale, indexed: Today.AddDays(-2),
            written: Today.AddDays(2));
        var interrupted = TestDocumentService.Item(Path.Combine(data.Path, "Interrupted.txt"), IndexState.Failed, written: Today.AddDays(-1));
        var ready = TestDocumentService.Item(Path.Combine(data.Path, "Recent.pdf"), indexed: Today);
        var source = new TestDocumentService { Items = [old, ready, missing, interrupted] };
        using var host = CreateHost(data, source);

        await InWindowAsync(host, async (_, vm) =>
        {
            Assert.Equal([ready.Document.DocumentId, interrupted.Document.DocumentId, old.Document.DocumentId, missing.Document.DocumentId],
                vm.VisibleDocuments.Select(row => row.Id));
            vm.SelectedDocument = vm.VisibleDocuments[1];
            Assert.Equal("Indexing did not finish", vm.Card?.Warning);
            vm.SetLanguageCommand.Execute(AppLanguage.Ru);
            Assert.Equal("Индексация не завершена", vm.Card?.Warning);
            Assert.True(vm.Card?.ShowWarningAction);
            vm.SetLanguageCommand.Execute(AppLanguage.En);
            vm.SelectedDocument = vm.VisibleDocuments[2];
            Assert.Equal("The document has changed.", vm.Card?.Warning);
            Assert.True(vm.Card?.ShowWarningAction);
            vm.SelectedDocument = vm.VisibleDocuments[3];
            Assert.Equal("The source file is unavailable.", vm.Card?.Warning);
            Assert.False(vm.ReindexCommand.CanExecute(null));
            Assert.Equal(0, source.Opens);
            var delete = vm.DeleteIndexCommand.ExecuteAsync(null);
            Assert.Equal("Delete the index?", vm.Confirmation?.Title);
            vm.RejectDocumentConfirmationCommand.Execute(null);
            await delete;
            Assert.Equal(0, source.Deletes);
            delete = vm.DeleteIndexCommand.ExecuteAsync(null);
            vm.AcceptDocumentConfirmationCommand.Execute(null);
            await delete;
            Assert.Equal(1, source.Deletes);
            Assert.DoesNotContain(vm.VisibleDocuments, row => row.Id == missing.Document.DocumentId);
        });
    }

    [Fact]
    public async Task Open_ListRefreshFails_KeepsIndexingOutcomeAndPreviousList()
    {
        using var data = new TestData();
        var item = TestDocumentService.Item(Path.Combine(data.Path, "Previous.txt"));
        var source = new TestDocumentService { Items = [item] };
        source.Build = (path, _, _, _) =>
        {
            source.ListFailure = new IOException("Synthetic list failure.");
            return Task.FromResult(new IndexingOutcome(IndexingStatus.Indexed, TestDocumentService.Item(path).Document, []));
        };
        using var host = CreateHost(data, source);

        await InWindowAsync(host, async (_, vm) =>
        {
            await vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { Path.Combine(data.Path, "New.txt") });

            Assert.Equal(IndexingStatus.Indexed, vm.LastIndexingStatus);
            Assert.Null(vm.Notice);
            Assert.Null(vm.ProgressDisplay);
            Assert.Equal(item.Document.DocumentId, Assert.Single(vm.VisibleDocuments).Id);
        });
    }

    [Fact]
    public async Task DeleteIndex_DeleteFails_ShowsLocalizedErrorAndKeepsDocument()
    {
        using var data = new TestData();
        var item = TestDocumentService.Item(Path.Combine(data.Path, "Ready.txt"));
        var source = new TestDocumentService
        {
            Items = [item],
            Delete = _ => Task.FromException(new IOException("Synthetic delete failure."))
        };
        using var host = CreateHost(data, source);

        await InWindowAsync(host, async (_, vm) =>
        {
            vm.SelectedDocument = Assert.Single(vm.VisibleDocuments);
            var delete = vm.DeleteIndexCommand.ExecuteAsync(null);
            vm.AcceptDocumentConfirmationCommand.Execute(null);
            await delete;

            Assert.Equal("Couldn't delete the index.", vm.Notice?.Description);
            vm.SetLanguageCommand.Execute(AppLanguage.Ru);
            Assert.Equal("Не удалось удалить индекс.", vm.Notice?.Description);
            Assert.Equal(item.Document.DocumentId, vm.SelectedDocument?.Id);
            Assert.Equal(item, Assert.Single(source.Items));
        });
    }

    private Task<bool> InWindowAsync(IHost host, Func<MainWindow, MainWindowViewModel, Task> test) => fixture.Session.Dispatch(async () =>
    {
        await host.Services.GetRequiredService<ISettingsStore>().SaveAsync(new(Language: AppLanguage.En), Token);
        var window = App.CreateWindow(host);
        var viewModel = Assert.IsType<MainWindowViewModel>(window.DataContext);
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            await Assert.IsAssignableFrom<Task>(viewModel.InitializeCommand.ExecutionTask).WaitAsync(Deadline, Token);
            Assert.True(viewModel.IsReady);
            Dispatcher.UIThread.RunJobs();
            await test(window, viewModel);
        }
        finally
        {
            viewModel.CancelPendingWork();
            await viewModel.FinishPendingWorkAsync().WaitAsync(Deadline, Token);
            if (window.IsVisible)
            {
                window.Close();
            }
        }
        return true;
    }, Token);

    private static IHost CreateHost(TestData data, TestDocumentService source, TestDocumentPicker? picker = null,
        TimeProvider? clock = null) => DesktopHost.Build(new(data.Path), services =>
    {
        services.AddSingleton<IDocumentService>(source);
        services.AddSingleton<IDocumentFilePicker>(picker ?? new TestDocumentPicker());
        if (clock is not null)
        {
            services.AddSingleton(clock);
        }
    });

    private static Progress PageProgress() => new(IndexingStage.Extracting, 0.46)
    {
        Unit = IndexingUnit.Pages,
        ProcessedUnits = 712,
        TotalUnits = 1540,
        Warnings = [new(ExtractionWarningCode.PartiallyScanned, [3, 15], null)]
    };

    private static async Task UntilAsync(Func<bool> condition)
    {
        var timeout = Stopwatch.StartNew();
        while (!condition() && timeout.Elapsed < Deadline)
        {
            await Task.Delay(10, Token);
        }
        Assert.True(condition(), "The UI did not reach the expected state.");
    }

    private static T Find<T>(Control root, string name) where T : Control => Assert.IsType<T>(root.FindControl<T>(name));

    private static void Click(Window window, Button button)
    {
        Dispatcher.UIThread.RunJobs();
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
        Assert.NotNull(point);
        window.MouseDown(point.Value, MouseButton.Left);
        window.MouseUp(point.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<string> WriteSourceAsync(TestData data, string name)
    {
        string path = Path.Combine(data.Path, name);
        await File.WriteAllTextAsync(path, "A synthetic calibration checklist.", Token);
        return path;
    }

    private static async Task<DataTransfer> TransferAsync(Window window, params string[] paths)
    {
        var transfer = new DataTransfer();
        foreach (string path in paths)
        {
            var storage = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
            transfer.Add(DataTransferItem.CreateFile(Assert.IsAssignableFrom<IStorageFile>(storage)));
        }
        return transfer;
    }

    private static DragEventArgs RaiseDrag(Window window, RoutedEvent<DragEventArgs> dragEvent, DataTransfer files)
    {
        var args = new DragEventArgs(dragEvent, files, window, new Point(500, 350), KeyModifiers.None);
        window.RaiseEvent(args);
        return args;
    }
}
