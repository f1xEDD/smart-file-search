using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using Xunit;
using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class SearchResultsTests
{
    [Theory]
    [InlineData(1280, 0)]
    [InlineData(960, 1)]
    public async Task Preview_LongPreviousPassage_AlignsMainPassageWithViewportTop(int width, int previewRow)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var fragments = MakeFragments(source.Items[0].Document.DocumentId, 3);
        fragments[0] = fragments[0] with
        {
            Text = string.Join('\n', Enumerable.Repeat("Synthetic measurements are recorded in the ledger.", 50))
        };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var search = new FakeSearch();
        var reader = new PreviewReader(async (_, id, token) =>
        {
            if (id == 0)
            {
                await release.Task.WaitAsync(token);
            }

            return Found(fragments[id]);
        });
        using var host = CreateHost(data, source, search, configure: services => services.AddSingleton<IFragmentService>(reader));
        await InWindowAsync(host, async (window, vm) =>
        {
            window.Width = width;
            await UntilAsync(() => window.ClientSize.Width == width);
            await ShowResultsAsync(vm, search, Success(NewResult(fragments[1].Text, 1)));
            var view = ResultsView(window);
            var scroll = Find<ScrollViewer>(view, "PreviewScroll");
            var presenter = Assert.Single(scroll.GetVisualDescendants().OfType<ScrollContentPresenter>());
            Assert.Equal(previewRow, Grid.GetRow(Find<Border>(view, "PreviewColumn")));

            try
            {
                vm.SelectedResult = vm.Results[0];
                AssertTopAligned();
            }
            finally
            {
                release.TrySetResult();
            }

            await vm.FinishPendingWorkAsync();
            AssertTopAligned();
            Assert.True(Find<StackPanel>(view, "PreviousPassage").Bounds.Height > scroll.Viewport.Height);
            Click(window, Find<Button>(view, "NextFragment"));
            await vm.FinishPendingWorkAsync();
            Assert.Equal(fragments[2].Text, vm.SteppedPreview?.Text);
            AssertTopAligned();
            Click(window, Find<Button>(view, "PreviousFragment"));
            await vm.FinishPendingWorkAsync();
            Assert.False(vm.CanReturnToResult);
            AssertTopAligned();

            void AssertTopAligned()
            {
                Dispatcher.UIThread.RunJobs();
                var main = Find<StackPanel>(view, "MainPassage");
                var position = main.TranslatePoint(default, presenter);
                Assert.NotNull(position);
                Assert.InRange(position.Value.Y, 0, 8);
                Assert.True(position.Value.Y < scroll.Viewport.Height);
            }
        });
    }

    [Theory]
    [InlineData(0, 0, null, 1, null)]
    [InlineData(1, 2, 0, 3, null)]
    [InlineData(4, 4, 3, null, null)]
    [InlineData(1, 2, null, 3, 0)]
    public async Task Preview_SelectResult_ShowsNeighboursAtMergedBoundsAndSurvivesFailure(
        int first, int last, int? previous, int? next, int? unavailable)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var document = source.Items[0].Document;
        var fragments = MakeFragments(document.DocumentId, 5);
        var reader = new PreviewReader((_, id, _) => id == unavailable
            ? Task.FromException<FragmentReadOutcome>(new IOException("Synthetic fragment failure."))
            : Task.FromResult(Found(fragments[id])));
        var row = NewResult("Matched text", first, [new(0, 7)]) with { FragmentIds = first == last ? [first] : [first, last] };
        using var host = CreateHost(data, source, new FakeSearch(), configure: services =>
            services.AddSingleton<IFragmentService>(reader));
        var search = (FakeSearch)host.Services.GetRequiredService<ISearchService>();
        await InWindowAsync(host, async (window, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(row));
            vm.SelectedResult = vm.Results[0];
            await vm.FinishPendingWorkAsync();
            Dispatcher.UIThread.RunJobs();

            var view = ResultsView(window);
            Assert.Same(row, Find<HighlightedText>(view, "PreviewText").Result);
            Assert.Equal(previous is int left ? new PreviewPassage(fragments[left].Text, $"line {left + 1}") : null, vm.PreviousPreview);
            Assert.Equal(next is int right ? new PreviewPassage(fragments[right].Text, $"line {right + 1}") : null, vm.NextPreview);
            Assert.Equal(previous.HasValue, Find<StackPanel>(view, "PreviousPassage").IsVisible);
            Assert.Equal(next.HasValue, Find<StackPanel>(view, "NextPassage").IsVisible);
        });
    }

    [Fact]
    public async Task Preview_SelectionChangesDuringRead_CancelsAndIgnoresLateNeighbours()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var fragments = MakeFragments(source.Items[0].Document.DocumentId, 6);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var search = new FakeSearch();
        var reader = new PreviewReader(async (_, id, token) =>
        {
            Assert.False(Dispatcher.UIThread.CheckAccess());
            if (id == 0)
            {
                using var registration = token.Register(() => cancelled.TrySetResult());
                started.TrySetResult();
                await release.Task;
            }

            return Found(fragments[id]);
        });
        using var host = CreateHost(data, source, search, configure: services => services.AddSingleton<IFragmentService>(reader));
        await InWindowAsync(host, async (_, vm) =>
        {
            try
            {
                await ShowResultsAsync(vm, search, Success(NewResult("First", 1), NewResult("Second", 4)));
                vm.SelectedResult = vm.Results[0];
                await started.Task.WaitAsync(HeadlessFixture.WaitTimeout, Token);
                vm.SelectedResult = vm.Results[1];
                await cancelled.Task.WaitAsync(HeadlessFixture.WaitTimeout, Token);
                await UntilAsync(() => vm.PreviousPreview?.Text == fragments[3].Text && vm.NextPreview?.Text == fragments[5].Text);
            }
            finally
            {
                release.TrySetResult();
            }

            await vm.FinishPendingWorkAsync();
            Assert.Equal(fragments[3].Text, vm.PreviousPreview?.Text);
            Assert.Equal(fragments[5].Text, vm.NextPreview?.Text);
            Assert.Equal("Second", vm.SelectedResult?.Result.Text);
        });
    }

    [Fact]
    public async Task Preview_AltArrowsAndButtons_StepAtEdgesAndRestoreResultWithoutChangingSelection()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var fragments = MakeFragments(source.Items[0].Document.DocumentId, 3);
        var search = new FakeSearch();
        using var host = CreateHost(data, source, search,
            configure: services => services.AddSingleton<IFragmentService>(ReaderFor(fragments)));
        await InWindowAsync(host, async (window, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(NewResult("Matched text", 1, [new(0, 7)]), NewResult("Another match", 2)));
            var result = vm.Results[0];
            vm.SelectedResult = result;
            await vm.FinishPendingWorkAsync();
            var view = ResultsView(window);
            var left = Find<Button>(view, "PreviousFragment");
            var right = Find<Button>(view, "NextFragment");
            Assert.Equal("Previous fragment", AutomationProperties.GetName(left));
            Assert.Equal("Previous fragment", ToolTip.GetTip(left));
            Assert.Equal("Next fragment", AutomationProperties.GetName(right));
            Assert.Equal("Next fragment", ToolTip.GetTip(right));

            await StepAsync(Key.Left, PhysicalKey.ArrowLeft, 0);
            Assert.False(left.IsEffectivelyEnabled);
            Press(window, Key.Left, PhysicalKey.ArrowLeft, RawInputModifiers.Alt);
            Assert.Equal(fragments[0].Text, vm.SteppedPreview?.Text);
            Press(window, Key.Right, PhysicalKey.ArrowRight, RawInputModifiers.Alt);
            await vm.FinishPendingWorkAsync();
            Assert.False(vm.CanReturnToResult);
            Assert.Same(result.Result, Find<HighlightedText>(view, "PreviewText").Result);
            await StepAsync(Key.Right, PhysicalKey.ArrowRight, 2);
            Assert.False(right.IsEffectivelyEnabled);
            Press(window, Key.Right, PhysicalKey.ArrowRight, RawInputModifiers.Alt);
            Assert.Equal(fragments[2].Text, vm.SteppedPreview?.Text);

            Click(window, Find<Button>(view, "BackToResult"));
            await vm.FinishPendingWorkAsync();
            Assert.False(vm.CanReturnToResult);
            Assert.True(Find<HighlightedText>(view, "PreviewText").IsVisible);
            Assert.Same(result.Result, Find<HighlightedText>(view, "PreviewText").Result);
            Click(window, right);
            await vm.FinishPendingWorkAsync();
            Assert.Equal(fragments[2].Text, vm.SteppedPreview?.Text);
            vm.SelectedResult = vm.Results[1];
            await vm.FinishPendingWorkAsync();
            Assert.False(vm.CanReturnToResult);
            Assert.Equal("Another match", Find<HighlightedText>(view, "PreviewText").Result?.Text);

            async Task StepAsync(Key key, PhysicalKey physicalKey, int expected)
            {
                Press(window, key, physicalKey, RawInputModifiers.Alt);
                await vm.FinishPendingWorkAsync();
                Assert.Equal(fragments[expected].Text, vm.SteppedPreview?.Text);
                Assert.True(Find<CopyTextBlock>(view, "SteppedText").IsVisible);
                Assert.False(Find<HighlightedText>(view, "PreviewText").IsVisible);
                Assert.Same(result, vm.SelectedResult);
                Assert.Same(result, view.ResultsList.SelectedItem);
            }
        });
    }

    [Theory]
    [InlineData(false, 2, 1)]
    [InlineData(true, 5, 6)]
    public async Task Preview_StepsIntoEitherEndOfMergedResult_RestoresHighlightsAndOuterNeighbours(
        bool forwardFirst, int steppedId, int outerNeighbourId)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var fragments = MakeFragments(source.Items[0].Document.DocumentId, 8);
        var search = new FakeSearch();
        using var host = CreateHost(data, source, search,
            configure: services => services.AddSingleton<IFragmentService>(ReaderFor(fragments)));
        await InWindowAsync(host, async (window, vm) =>
        {
            var merged = NewResult("Merged match", 3, [new(0, 6)]) with { FragmentIds = [3, 4] };
            await ShowResultsAsync(vm, search, Success(merged));
            var row = vm.Results[0];
            vm.SelectedResult = row;
            await vm.FinishPendingWorkAsync();
            var view = ResultsView(window);
            Click(window, Find<Button>(view, forwardFirst ? "NextFragment" : "PreviousFragment"));
            await vm.FinishPendingWorkAsync();
            Assert.Equal(fragments[steppedId].Text, vm.SteppedPreview?.Text);
            Assert.Equal(fragments[outerNeighbourId].Text, (forwardFirst ? vm.NextPreview : vm.PreviousPreview)?.Text);
            Click(window, Find<Button>(view, forwardFirst ? "PreviousFragment" : "NextFragment"));
            await vm.FinishPendingWorkAsync();
            Assert.Same(row, view.ResultsList.SelectedItem);
            Assert.Null(vm.SteppedPreview);
            Assert.False(Find<Button>(view, "BackToResult").IsVisible);
            var main = Find<HighlightedText>(view, "PreviewText");
            Assert.True(main.IsVisible);
            Assert.Same(merged, main.Result);
            Assert.Equal(fragments[2].Text, vm.PreviousPreview?.Text);
            Assert.Equal(fragments[5].Text, vm.NextPreview?.Text);
        });
    }

    [Fact]
    public async Task Preview_AltRightInSearchBox_LeavesPreviewUnchanged()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var fragments = MakeFragments(source.Items[0].Document.DocumentId, 3);
        var search = new FakeSearch();
        using var host = CreateHost(data, source, search,
            configure: services => services.AddSingleton<IFragmentService>(ReaderFor(fragments)));
        await InWindowAsync(host, async (window, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(NewResult("Matched text", 1)));
            var row = vm.Results[0];
            vm.SelectedResult = row;
            await vm.FinishPendingWorkAsync();
            Assert.True(vm.StepNextCommand.CanExecute(null));
            Assert.True(SearchField(window).Focus());
            Press(window, Key.Right, PhysicalKey.ArrowRight, RawInputModifiers.Alt);
            await vm.FinishPendingWorkAsync();
            Assert.Same(row, vm.SelectedResult);
            Assert.Null(vm.SteppedPreview);
            Assert.Equal(fragments[2].Text, vm.NextPreview?.Text);
        });
    }

    [Theory]
    [InlineData(FragmentReadStatus.IndexNotReady)]
    [InlineData(FragmentReadStatus.IndexUnavailable)]
    public async Task Preview_IndexFailure_HidesNeighboursAndShowsReindexOnlyWhenNotReady(FragmentReadStatus status)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var ready = source.Items[0];
        var fragments = MakeFragments(ready.Document.DocumentId, 3);
        var search = new FakeSearch();
        var reader = new PreviewReader((_, id, _) => Task.FromResult(id == 0 ? new(status) : Found(fragments[id])));
        using var host = CreateHost(data, source, search, configure: services => services.AddSingleton<IFragmentService>(reader));
        await InWindowAsync(host, async (window, vm) =>
        {
            bool notReady = status == FragmentReadStatus.IndexNotReady;
            await ShowResultsAsync(vm, search, Success(NewResult("Matched text", 1)));
            if (notReady)
            {
                source.Items = [ready with { Document = ready.Document with { IndexState = IndexState.Stale } }];
            }

            var row = vm.Results[0];
            vm.SelectedResult = row;
            await vm.FinishPendingWorkAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.Null(vm.PreviousPreview);
            Assert.Null(vm.NextPreview);
            var view = ResultsView(window);
            var main = Find<HighlightedText>(view, "PreviewText");
            Assert.True(main.IsEffectivelyVisible);
            Assert.Same(row.Result, main.Result);
            Assert.Equal(notReady, vm.ShowIndexWarning);
            Assert.Equal(notReady ? IndexState.Stale : IndexState.Ready, vm.OpenDocument?.Item?.Document.IndexState);
            if (notReady)
            {
                var banner = Find<TextBlock>(view, "SearchMessage");
                Assert.True(banner.IsEffectivelyVisible);
                Assert.Equal(vm.Text["SearchRecreateIndex"], banner.Text);
                var reindex = Find<Button>(view, "SearchAction");
                Assert.True(reindex.IsEffectivelyVisible);
                Assert.Equal(vm.Text["Reindex"], reindex.Content);
                Assert.False(vm.CanSearch);
            }
            else
            {
                Assert.True(vm.CanSearch);
                Assert.Null(vm.SearchMessageTitle);
            }
        });
    }

    [Theory]
    [InlineData("search")]
    [InlineData("document")]
    [InlineData("reindex")]
    public async Task Preview_ContextChanges_DropSteppedPassageAndLateNeighbours(string transition)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data, "first.txt", "second.txt");
        var document = source.Items[0].Document;
        var fragments = MakeFragments(document.DocumentId, 5);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var search = new FakeSearch();
        var reader = new PreviewReader(async (_, id, token) =>
        {
            if (id == 4)
            {
                using var registration = token.Register(() => cancelled.TrySetResult());
                started.TrySetResult();
                await release.Task;
            }

            return Found(fragments[id]);
        });
        using var host = CreateHost(data, source, search, configure: services => services.AddSingleton<IFragmentService>(reader));
        await InWindowAsync(host, async (_, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(NewResult("Initial result", 1)));
            vm.SelectedResult = vm.Results[0];
            await vm.FinishPendingWorkAsync();
            vm.StepNextCommand.Execute(null);
            await vm.FinishPendingWorkAsync();
            Assert.Equal(fragments[3].Text, vm.NextPreview?.Text);
            try
            {
                vm.StepNextCommand.Execute(null);
                await started.Task.WaitAsync(HeadlessFixture.WaitTimeout, Token);
                Assert.Equal(fragments[3].Text, vm.SteppedPreview?.Text);
                Assert.Equal(fragments[2].Text, vm.PreviousPreview?.Text);

                switch (transition)
                {
                    case "search":
                        search.Respond = (_, _) => Task.FromResult(Success(NewResult("New search result")));
                        vm.QueryText = "new query";
                        vm.SubmitQuery();
                        await UntilAsync(() => vm.Results is [{ Result.Text: "New search result" }]);
                        break;
                    case "document":
                        vm.SelectedDocument = vm.VisibleDocuments.Single(row => row.Name == "second.txt");
                        Assert.Equal("second.txt", vm.OpenDocument?.Name);
                        break;
                    case "reindex":
                        source.Build = (_, _, _, _) => Task.FromResult(new IndexingOutcome(IndexingStatus.Indexed, document, []));
                        await vm.ReindexCommand.ExecuteAsync(null);
                        Assert.True(source.LastRequest?.Force);
                        break;
                }

                await cancelled.Task.WaitAsync(HeadlessFixture.WaitTimeout, Token);
                AssertPreviewReset();
            }
            finally
            {
                release.TrySetResult();
            }

            await vm.FinishPendingWorkAsync();
            AssertPreviewReset();

            void AssertPreviewReset()
            {
                Assert.Null(vm.SelectedResult);
                Assert.Null(vm.SteppedPreview);
                Assert.Null(vm.PreviousPreview);
                Assert.Null(vm.NextPreview);
                Assert.False(vm.CanReturnToResult);
                Assert.False(vm.StepPreviousCommand.CanExecute(null));
                Assert.False(vm.StepNextCommand.CanExecute(null));
            }
        });
    }

    [Fact]
    public async Task RecentQuery_OriginalDocumentWasDeleted_ShowsLocalizedMissingDocumentTooltip()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data, "first.txt", "second.txt");
        var search = new FakeSearch();
        using var host = CreateHost(data, source, search);
        await InWindowAsync(host, async (window, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(NewResult("Initial result")));
            Assert.Equal("first.txt", ToolTip.GetTip(await FindRecentAsync()));
            var deletion = vm.DeleteIndexCommand.ExecuteAsync(null);
            await UntilAsync(() => vm.HasDocumentConfirmation);
            vm.AcceptDocumentConfirmationCommand.Execute(null);
            await deletion;
            vm.SelectedDocument = Assert.Single(vm.VisibleDocuments);
            var recent = await FindRecentAsync();
            Assert.Equal("The document is no longer in the library.", ToolTip.GetTip(recent));
            vm.SetLanguageCommand.Execute(AppLanguage.Ru);
            recent = await FindRecentAsync();
            Assert.Equal("Документа больше нет в библиотеке.", ToolTip.GetTip(recent));
            Click(window, recent);
            await vm.FinishPendingWorkAsync();
            Assert.Equal(source.Items[0].Document.DocumentId, search.Searches.Last().DocumentId);
            Assert.Equal("test query", search.Searches.Last().Query.Text);

            async Task<Button> FindRecentAsync() => await Dispatcher.UIThread.InvokeAsync(() =>
                Find<StackPanel>(window, "RecentSearches").GetVisualDescendants().OfType<Button>()
                    .Single(button => button.DataContext is RecentQueryRow { Item.Query: "test query" }),
                DispatcherPriority.Background);
        });
    }

    [Theory]
    [InlineData(FileFormat.Pdf, "handbook.pdf", "pp. 12–13 · Procedure")]
    [InlineData(FileFormat.Docx, "handbook.docx", "Operations › Procedure · para. 5")]
    [InlineData(FileFormat.Txt, "handbook.txt", "lines 8–9")]
    public async Task Preview_CopyButtonAndShortcut_WritePlainTextAndLocalizedLocation(FileFormat format, string name, string location)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data, name);
        var document = source.Items[0].Document with { Format = format };
        source.Items = [new(document, true)];
        var search = new FakeSearch();
        using var clock = new ManualClock();
        using var host = CreateHost(data, source, search, clock);
        const string main = "Matched text\r\nfrom the document.\rAnother paragraph.\nLast line.";
        string expected = string.Join(Environment.NewLine, "Matched text", "from the document.", "Another paragraph.",
            "Last line.", "", $"{name} · {location}");
        var row = NewResult(main, highlights: [new(0, 7)]) with
        {
            Location = new(0, main.Length, 12, 13, paragraphIndex: 4, lineStart: 8, lineEnd: 9),
            SectionPath = new(["Operations", "Procedure"])
        };
        await InWindowAsync(host, async (window, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(row));
            vm.SelectedResult = vm.Results[0];
            var clipboard = Assert.IsAssignableFrom<IClipboard>(window.Clipboard);
            var view = ResultsView(window);
            Click(window, Find<Button>(view, "CopyPreview"));
            await vm.FinishPendingWorkAsync();
            Assert.Equal(expected, await clipboard.TryGetTextAsync());
            Assert.True(Find<TextBlock>(view, "CopiedConfirmation").IsVisible);
            clock.Advance(2000);
            await UntilAsync(() => !vm.PreviewCopied);

            Assert.True(SearchField(window).Focus());
            await clipboard.SetTextAsync("Sentinel");
            Press(window, Key.C, PhysicalKey.C, Modifier | RawInputModifiers.Shift);
            await vm.FinishPendingWorkAsync();
            Assert.Equal(expected, await clipboard.TryGetTextAsync());
            Assert.True(vm.PreviewCopied);
        });
    }

    [Fact]
    public async Task Preview_StandardCopyInSearchField_CopiesSelectedQueryText()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var search = new FakeSearch();
        using var host = CreateHost(data, source, search);
        await InWindowAsync(host, async (window, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(NewResult("Document passage")));
            vm.SelectedResult = vm.Results[0];
            var clipboard = Assert.IsAssignableFrom<IClipboard>(window.Clipboard);
            await clipboard.SetTextAsync("Sentinel");
            var field = SearchField(window);
            Assert.True(field.Focus());
            field.SelectAll();
            Press(window, Key.C, PhysicalKey.C, Modifier);
            Assert.Equal("test query", await clipboard.TryGetTextAsync());
            Assert.False(vm.PreviewCopied);
        });
    }

    [Fact]
    [Trait("AC", "AC-12")]
    public async Task Preview_StoredWindowsUncSource_DisablesOpeningAndShowsUnavailable()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows UNC path required.");

        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var item = source.Items[0];
        string local = item.Document.FilePath;
        string unc = $@"\\localhost\{local[0]}$\{local[3..]}";
        Assert.SkipUnless(File.Exists(unc), "The loopback admin share for the synthetic file is unavailable.");
        source.Items = [item with { Document = item.Document with { FilePath = unc } }];
        var search = new FakeSearch();
        var launcher = new PreviewLauncher();
        using var host = CreateHost(data, source, search, configure: services => services.AddSingleton<ISourceLauncher>(launcher));
        await InWindowAsync(host, async (window, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(NewResult("Document passage")));
            vm.SelectedResult = vm.Results[0];
            await vm.FinishPendingWorkAsync();

            var view = ResultsView(window);
            Assert.False(Find<Button>(view, "OpenSource").IsEffectivelyEnabled);
            Assert.True(vm.ShowSourceMissing);
            Press(window, Key.O, PhysicalKey.O, Modifier | RawInputModifiers.Shift);
            await vm.FinishPendingWorkAsync();
            Assert.Empty(launcher.Paths);
        });
    }

    [Fact]
    public async Task Preview_OpenSourceButtonAndShortcut_OpenExistingFileAndDisableWhenMissing()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        string path = source.Items[0].Document.FilePath;
        var search = new FakeSearch();
        var launcher = new PreviewLauncher();
        using var host = CreateHost(data, source, search, configure: services => services.AddSingleton<ISourceLauncher>(launcher));
        await InWindowAsync(host, async (window, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(NewResult("Document passage")));
            vm.SelectedResult = vm.Results[0];
            var view = ResultsView(window);
            var open = Find<Button>(view, "OpenSource");
            Assert.True(open.IsEffectivelyEnabled);
            Click(window, open);
            await vm.FinishPendingWorkAsync();
            Assert.Equal(path, Assert.Single(launcher.Paths));

            Press(window, Key.O, PhysicalKey.O, Modifier | RawInputModifiers.Shift);
            await vm.FinishPendingWorkAsync();
            Assert.Equal(new[] { path, path }, launcher.Paths);
            File.Delete(path);
            Press(window, Key.O, PhysicalKey.O, Modifier | RawInputModifiers.Shift);
            await vm.FinishPendingWorkAsync();
            Assert.False(open.IsEffectivelyEnabled);
            Assert.True(vm.ShowSourceMissing);
            Assert.Equal("Source unavailable", ToolTip.GetTip(Find<Border>(view, "OpenSourceTarget")));
            Press(window, Key.O, PhysicalKey.O, Modifier | RawInputModifiers.Shift);
            Assert.Equal(2, launcher.Paths.Count);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preview_SourceLauncherFails_ShowsLocalizedMessageInDocumentArea(bool throws)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var search = new FakeSearch();
        var launcher = new PreviewLauncher
        {
            Open = () => throws ? Task.FromException<bool>(new IOException("Synthetic launcher failure.")) : Task.FromResult(false)
        };
        using var host = CreateHost(data, source, search, configure: services => services.AddSingleton<ISourceLauncher>(launcher));
        await InWindowAsync(host, async (window, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(NewResult("Document passage")));
            vm.SelectedResult = vm.Results[0];
            Press(window, Key.O, PhysicalKey.O, Modifier | RawInputModifiers.Shift);
            await vm.FinishPendingWorkAsync();
            var message = Find<TextBlock>(Find<DocumentView>(window, "DocumentPage"), "SourceOpenError");
            Assert.True(message.IsEffectivelyVisible);
            Assert.Equal("Couldn’t open the source file in the system app.", message.Text);
            vm.SetLanguageCommand.Execute(AppLanguage.Ru);
            Assert.Equal("Не удалось открыть исходный файл в системном приложении.", message.Text);
        });
    }

    [Fact]
    public async Task Preview_RapidFragmentSteps_KeepDispatcherWithinLatencyBudget()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var fragments = MakeFragments(source.Items[0].Document.DocumentId, 65);
        var search = new FakeSearch();
        var releaseBurst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new PreviewReader(async (_, id, token) =>
        {
            if (id == 3)
            {
                await releaseBurst.Task.WaitAsync(token);
            }

            await Task.Delay(8, token);
            return Found(fragments[id]);
        });
        using var host = CreateHost(data, source, search, configure: services => services.AddSingleton<IFragmentService>(reader));
        await InWindowAsync(host, async (window, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(NewResult("Initial result", 1)));
            var row = vm.Results[0];
            vm.SelectedResult = row;
            await vm.FinishPendingWorkAsync();
            Assert.True(Find<Button>(ResultsView(window), "CopyPreview").Focus());
            var samples = Task.Run(async () =>
            {
                var values = new List<double>();
                for (int i = 0; i < 50; i++)
                {
                    long start = Stopwatch.GetTimestamp();
                    values.Add(await Dispatcher.UIThread.InvokeAsync(() => Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                        DispatcherPriority.Background, Token));
                    await Task.Delay(10, Token);
                }

                return values.Order().ToArray();
            }, Token);

            try
            {
                for (int press = 0; press < 50; press++)
                {
                    Press(window, Key.Right, PhysicalKey.ArrowRight, RawInputModifiers.Alt);
                }

                Assert.Equal(fragments[2].Text, vm.SteppedPreview?.Text);
                Assert.False(vm.StepNextCommand.CanExecute(null));
            }
            finally
            {
                releaseBurst.TrySetResult();
            }

            await vm.FinishPendingWorkAsync();
            Assert.Same(row, vm.SelectedResult);
            Assert.Equal(fragments[1].Text, vm.PreviousPreview?.Text);
            Assert.Equal(fragments[3].Text, vm.NextPreview?.Text);
            for (int id = 3; id <= 40; id++)
            {
                Press(window, Key.Right, PhysicalKey.ArrowRight, RawInputModifiers.Alt);
                Assert.Equal(fragments[id].Text, vm.SteppedPreview?.Text);
                await UntilAsync(() => vm.NextPreview?.Text == fragments[id + 1].Text);
            }

            var latencies = await samples.WaitAsync(HeadlessFixture.WaitTimeout, Token);
            double p95 = latencies[(int)Math.Ceiling(latencies.Length * 0.95) - 1];
            output.WriteLine(FormattableString.Invariant($"Fragment dispatcher latency: p95={p95:F2} ms, max={latencies[^1]:F2} ms"));
            Assert.InRange(p95, 0, 100);
            Assert.InRange(latencies[^1], 0, 250);
        });
    }

    private static async Task ShowResultsAsync(MainWindowViewModel vm, FakeSearch search, SearchOutcome outcome,
        string query = "test query")
    {
        if (vm.OpenDocument is null)
        {
            SelectFirst(vm);
        }

        search.Respond = (_, _) => Task.FromResult(outcome);
        vm.QueryText = query;
        vm.SubmitQuery();
        await vm.FinishPendingWorkAsync();
    }

    private static Fragment[] MakeFragments(Guid documentId, int count) =>
        [.. Enumerable.Range(0, count).Select(i =>
        {
            string text = $"Synthetic passage {i}";
            return new Fragment(i, documentId, text, new([]), "", new(0, text.Length, lineStart: i + 1, lineEnd: i + 1),
                i == 0 ? null : i - 1, i + 1 == count ? null : i + 1, 3);
        })];

    private static PreviewReader ReaderFor(Fragment[] fragments) => new((_, id, _) =>
        Task.FromResult(id >= 0 && id < fragments.Length ? Found(fragments[id]) : new(FragmentReadStatus.FragmentNotFound)));

    private static FragmentReadOutcome Found(Fragment fragment) => new(FragmentReadStatus.Found, fragment);

    private sealed class PreviewReader(Func<Guid, int, CancellationToken, Task<FragmentReadOutcome>>? read = null) : IFragmentService
    {
        public Task<FragmentReadOutcome> GetFragmentAsync(Guid documentId, int fragmentId, CancellationToken cancellationToken) =>
            read?.Invoke(documentId, fragmentId, cancellationToken) ?? Task.FromResult(new FragmentReadOutcome(FragmentReadStatus.FragmentNotFound));
    }

    private sealed class PreviewLauncher : ISourceLauncher
    {
        public List<string> Paths { get; } = [];
        public Func<Task<bool>> Open { get; init; } = () => Task.FromResult(true);

        public Task<bool> OpenAsync(TopLevel owner, string path, CancellationToken cancellationToken)
        {
            Paths.Add(path);
            return Open();
        }
    }
}
