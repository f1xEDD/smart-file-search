using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.History;
using SmartFileSearch.Core.Search;
using Xunit;
using static SmartFileSearch.Desktop.Tests.HeadlessFixture;
using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class SearchResultsTests(HeadlessFixture fixture, ITestOutputHelper output)
{
    private static readonly int[] LatencyScrollIndices = [50, 125, 190];
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static RawInputModifiers Modifier => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    [Fact]
    public async Task Search_DebounceBurstAndEnter_CallsOnceAfter250MillisecondsOrImmediately()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var fake = new FakeSearch();
        var clock = new ManualClock();
        using var host = CreateHost(data, source, fake, clock);

        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            Press(window, Key.F, PhysicalKey.F, Modifier);
            var field = SearchField(window);
            Assert.True(field.IsFocused);

            window.KeyTextInput("cal");
            clock.Advance(200);
            window.KeyTextInput("ib");
            clock.Advance(249);
            await Dispatcher.UIThread.InvokeAsync(() => Assert.Empty(fake.Searches));
            Assert.Equal("calib", vm.QueryText);
            clock.Advance(1);
            await UntilAsync(() => vm.HasResults);
            var live = Assert.Single(fake.Searches);
            Assert.Equal("calib", live.Query.Text);
            Assert.False(live.RecordHistory);
            Assert.Empty(fake.Recorded);

            field.Text = "calibration";
            Press(window, Key.Enter, PhysicalKey.Enter);
            await UntilAsync(() => vm.HasResults && fake.Recorded.Count == 1);
            Assert.Equal(["calib", "calibration"], fake.Searches.Select(call => call.Query.Text));
            Assert.All(fake.Searches, call => Assert.False(call.RecordHistory));
            Assert.Equal("calibration", Assert.Single(fake.Recorded).Query.Text);
            clock.Advance(500);
            await vm.FinishPendingWorkAsync();
            Assert.Equal(2, fake.Searches.Count);
        });
    }

    [Fact]
    public async Task Search_DebounceAndPendingResponse_KeepsPriorRowsUntilReplacementOrClear()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var clock = new ManualClock();
        var fake = new FakeSearch();
        using var host = CreateHost(data, source, fake, clock);

        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "initial";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();
            var oldRow = Assert.Single(vm.Results);
            vm.SelectedResult = oldRow;

            var reply = new TaskCompletionSource<SearchOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.Respond = (_, token) => reply.Task.WaitAsync(token);
            vm.QueryText = "replacement";
            clock.Advance(249);
            Dispatcher.UIThread.RunJobs();
            Assert.Single(fake.Searches);
            Assert.Same(oldRow, Assert.Single(vm.Results));
            Assert.Same(oldRow, vm.SelectedResult);
            var progress = Find<TextBlock>(ResultsView(window), "ResultsProgress");
            Assert.True(progress.IsVisible);
            Assert.Equal(vm.Text["Searching"], progress.Text);

            clock.Advance(1);
            await UntilAsync(() => fake.Searches.Count == 2);
            Assert.Same(oldRow, Assert.Single(vm.Results));
            Assert.Equal(vm.Text["Searching"], progress.Text);

            reply.SetResult(Success(NewResult("replacement row")));
            await vm.FinishPendingWorkAsync();
            Assert.Equal("replacement row", Assert.Single(vm.Results).Result.Text);
            Assert.Null(vm.SelectedResult);
            Assert.False(progress.IsVisible);

            vm.QueryText = "another input";
            vm.ClearQueryCommand.Execute(null);
            Assert.Empty(vm.Results);
            Assert.True(vm.ShowSearchPrompt);
            clock.Advance(250);
            await vm.FinishPendingWorkAsync();
            Assert.Equal(2, fake.Searches.Count);
        });
    }

    [Fact]
    public async Task Search_SupersededAndSwitchedDocument_CancelsAndIgnoresLateResults()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data, "first.txt", "second.txt");
        var release = new TaskCompletionSource<SearchOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ManualClock();
        var fake = new FakeSearch
        {
            Respond = async (call, token) =>
            {
                if (call.Query.Text == "old")
                {
                    using var registration = token.Register(() => cancelled.TrySetResult());
                    return await release.Task.WaitAsync(WaitTimeout, CancellationToken.None);
                }

                return Success(NewResult("current document"));
            }
        };
        using var host = CreateHost(data, source, fake, clock);

        await InWindowAsync(host, async (_, vm) =>
        {
            SelectFirst(vm);
            try
            {
                vm.QueryText = "old";
                clock.Advance(250);
                await UntilAsync(() => fake.Searches.Count == 1);
                vm.QueryText = "latest";
                await cancelled.Task.WaitAsync(WaitTimeout, Token);
                clock.Advance(250);
                await UntilAsync(() => vm.HasResults);
                Assert.Equal("current document", Assert.Single(vm.Results).Result.Text);

                release.SetResult(Success(NewResult("obsolete response")));
                await vm.FinishPendingWorkAsync();
                Assert.Equal("current document", Assert.Single(vm.Results).Result.Text);

                vm.SelectedDocument = vm.VisibleDocuments.Single(row => row.Name == "second.txt");
                Assert.Empty(vm.Results);
                Assert.Empty(vm.QueryText);
                Assert.Null(vm.SelectedResult);
                Assert.True(vm.ShowSearchPrompt);
            }
            finally
            {
                release.TrySetResult(Success());
            }
        });
    }

    [Fact]
    public async Task Search_ChangingToolbarOptions_RerunsImmediatelyAndResetsToSettingsOnDocumentSwitch()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data, "first.txt", "second.txt");
        var clock = new ManualClock();
        var fake = new FakeSearch();
        using var host = CreateHost(data, source, fake, clock);

        await InWindowAsync(host, async (_, vm) =>
        {
            SelectFirst(vm);
            Assert.True(vm.SearchExact);
            Assert.True(vm.SearchHigh);
            Assert.True(vm.SearchTen);
            vm.QueryText = "test";
            Assert.Empty(fake.Searches);
            vm.ChangeSearchModeCommand.Execute(SearchMode.Smart);
            await UntilAsync(() => fake.Searches.Count == 1 && vm.HasResults);
            vm.ChangeSearchSensitivityCommand.Execute(SearchSensitivity.Low);
            await UntilAsync(() => fake.Searches.Count == 2 && vm.HasResults);
            vm.ChangeSearchCountCommand.Execute("50");
            await UntilAsync(() => fake.Searches.Count == 3 && vm.HasResults);
            Assert.Equal([new SearchQuery("test", SearchMode.Smart, SearchSensitivity.High, 10),
                new("test", SearchMode.Smart, SearchSensitivity.Low, 10),
                new("test", SearchMode.Smart, SearchSensitivity.Low, 50)], fake.Searches.Select(call => call.Query));
            Assert.Empty(fake.Recorded);

            vm.SelectedDocument = vm.VisibleDocuments.Single(row => row.Name == "second.txt");
            Assert.True(vm.SearchExact);
            Assert.True(vm.SearchHigh);
            Assert.True(vm.SearchTen);
            var settings = await host.Services.GetRequiredService<ISettingsStore>().LoadAsync(Token);
            Assert.Equal((SearchMode.Exact, SearchSensitivity.High, 10),
                (settings.DefaultMode, settings.DefaultSensitivity, settings.MaxResults));
        }, new(Language: AppLanguage.En, DefaultMode: SearchMode.Exact, DefaultSensitivity: SearchSensitivity.High,
            MaxResults: 10));
    }

    [Fact]
    public async Task History_LiveSearchEnterSelectionAndRecentClick_RecordsOnlyExplicitQueries()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data, "first.txt", "second.txt");
        var clock = new ManualClock();
        var fake = new FakeSearch { Respond = (_, _) => Task.FromResult(Success(NewResult("first row"), NewResult("second row"))) };
        using var host = CreateHost(data, source, fake, clock);

        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "first phrase";
            clock.Advance(250);
            await vm.FinishPendingWorkAsync();
            Assert.Equal(2, vm.Results.Count);
            Assert.Empty(fake.Recorded);
            vm.SelectedResult = vm.Results[0];
            vm.SelectedResult = vm.Results[1];
            await vm.FinishPendingWorkAsync();
            Assert.Single(vm.RecentQueries);
            var first = Assert.Single(fake.Recorded);
            Assert.Equal("first phrase", first.Query.Text);

            vm.ChangeSearchModeCommand.Execute(SearchMode.Exact);
            vm.QueryText = "typed phrase";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();
            Assert.Equal(2, vm.RecentQueries.Count);
            vm.SelectedResult = vm.Results[0];
            await vm.FinishPendingWorkAsync();
            Assert.Equal(2, fake.Recorded.Count);

            vm.SelectedDocument = vm.VisibleDocuments.Single(row => row.Name == "second.txt");
            var sidebar = Find<StackPanel>(window, "RecentSearches");
            var recent = await Dispatcher.UIThread.InvokeAsync(() => sidebar.GetVisualDescendants().OfType<Button>()
                .Single(button => button.DataContext is RecentQueryRow { Item.Query: "typed phrase" }), DispatcherPriority.Background);
            var smart = sidebar.GetVisualDescendants().OfType<Button>()
                .Single(button => button.DataContext is RecentQueryRow { Item.Query: "first phrase" });
            Assert.Equal("first.txt", ToolTip.GetTip(recent));
            Assert.Equal("first.txt", ToolTip.GetTip(smart));
            Assert.Contains(recent.GetVisualDescendants().OfType<TextBlock>(), tag => tag.IsVisible && tag.Text == "Exact");
            Assert.DoesNotContain(smart.GetVisualDescendants().OfType<TextBlock>(), tag => tag.IsVisible && tag.Text == "Exact");
            Click(window, recent);
            await vm.FinishPendingWorkAsync();
            Assert.Equal("typed phrase", vm.QueryText);
            Assert.True(vm.SearchExact);
            Assert.Equal(vm.OpenDocument!.Id, fake.Searches.Last().DocumentId);
            Assert.Equal(2, fake.Recorded.Count);

            vm.HistoryEnabled = false;
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();
            vm.SelectedResult = vm.Results[0];
            await vm.FinishPendingWorkAsync();
            Assert.False(sidebar.IsVisible);
            Assert.Equal(2, fake.Recorded.Count);
        });
    }

    [Theory]
    [InlineData(SearchStatus.Succeeded)]
    [InlineData(SearchStatus.DocumentNotFound)]
    [InlineData(SearchStatus.IndexNotReady)]
    [InlineData(SearchStatus.IndexUnavailable)]
    [InlineData(SearchStatus.Cancelled)]
    public async Task History_EnterResponse_RecordsOnlySuccessfulQueries(SearchStatus status)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var fake = new FakeSearch
        {
            Respond = (_, _) => Task.FromResult(status == SearchStatus.Succeeded ? NoResults() : new SearchOutcome(status))
        };
        using var host = CreateHost(data, source, fake);

        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            Press(window, Key.F, PhysicalKey.F, Modifier);
            window.KeyTextInput("synthetic query");
            Press(window, Key.Enter, PhysicalKey.Enter);
            await vm.FinishPendingWorkAsync();

            Assert.False(Assert.Single(fake.Searches).RecordHistory);
            if (status == SearchStatus.Succeeded)
            {
                Assert.Equal(vm.Text["SearchNoResults"], vm.SearchMessageTitle);
                Assert.Equal("synthetic query", Assert.Single(fake.Recorded).Query.Text);
                Assert.Equal("synthetic query", Assert.Single(vm.RecentQueries).Query);
            }
            else
            {
                Assert.Empty(fake.Recorded);
                Assert.Empty(vm.RecentQueries);
            }
        });
    }

    [Fact]
    [Trait("AC", "AC-21")]
    public async Task Search_NoticeAndStatusResponses_ShowLocalizedMessagesAndApplicableActions()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data, "ready.txt", "stale.txt");
        var ready = source.Items[0];
        source.Items = source.Items.SetItem(1, source.Items[1] with
        {
            Document = source.Items[1].Document with { IndexState = IndexState.Stale }
        });
        var fake = new FakeSearch();
        using var host = CreateHost(data, source, fake);

        await InWindowAsync(host, async (_, vm) =>
        {
            SelectFirst(vm);
            Assert.True(vm.ShowSearchPrompt);
            Assert.Empty(fake.Searches);

            foreach (var code in new[] { QueryNoticeCode.EmptyQuery, QueryNoticeCode.StopWordsOnly })
            {
                await SubmitAsync(NoResults(new QueryNotice(code, [])));
                Assert.Equal(vm.Text["SearchPrompt"], vm.SearchMessageTitle);
                Assert.Null(vm.SearchActionLabel);
            }

            var success = Success(NewResult("calibration"));
            await SubmitAsync(success with
            {
                Response = success.Response! with
                {
                    Notices = [new(QueryNoticeCode.Truncated, ["64"]), new(QueryNoticeCode.TypoCorrected, []),
                        new(QueryNoticeCode.UnknownSyntax, [])]
                }
            });
            Assert.Equal([vm.Text.Format("SearchTruncated", 64), vm.Text["SearchTypo"], vm.Text["SearchSyntax"]],
                vm.SearchNotices.Select(notice => notice.Text));
            Assert.Equal(vm.SearchNotices[0], Assert.Single(vm.SearchNotices, notice => notice.IsBanner));
            vm.SetLanguageCommand.Execute(AppLanguage.Ru);
            Assert.Contains("64 понятий", vm.SearchNotices[0].Text, StringComparison.Ordinal);
            vm.SetLanguageCommand.Execute(AppLanguage.En);

            await SubmitAsync(NoResults());
            Assert.Equal(vm.Text["SearchNoResults"], vm.SearchMessageTitle);
            Assert.Equal(vm.Text["SearchLowerSensitivity"], vm.SearchActionLabel);
            await vm.SearchActionCommand.ExecuteAsync(null);
            Assert.Equal(SearchSensitivity.Low, fake.Searches.Last().Query.Sensitivity);
            Assert.Null(vm.SearchActionLabel);
            Assert.NotNull(vm.SearchMessageDetail);

            await SubmitAsync(new SearchOutcome(SearchStatus.Cancelled));
            Assert.Equal(vm.Text["SearchCancelled"], vm.SearchMessageTitle);
            Assert.Null(vm.SearchActionLabel);

            await SubmitAsync(new SearchOutcome(SearchStatus.IndexUnavailable));
            Assert.Equal(vm.Text["SearchUnavailable"], vm.SearchMessageTitle);
            Assert.Equal(vm.Text["Retry"], vm.SearchActionLabel);
            Assert.True(vm.ShowIndexWarning);
            fake.Respond = (_, _) => Task.FromResult(success);
            await vm.SearchActionCommand.ExecuteAsync(null);
            Assert.True(vm.HasResults);

            File.Delete(ready.Document.FilePath);
            await SubmitAsync(success);
            Assert.True(vm.HasResults);
            Assert.True(vm.ShowSourceMissing);
            Assert.False(vm.Card?.CanReindex);
            Assert.True(vm.CanSearch);

            await File.WriteAllTextAsync(ready.Document.FilePath, "Synthetic replacement.", Token);
            await SubmitAsync(new SearchOutcome(SearchStatus.IndexNotReady, Document: ready.Document with { IndexState = IndexState.Stale }));
            Assert.Equal(vm.Text["SearchRecreateIndex"], vm.SearchMessageTitle);
            Assert.Equal(vm.Text["SearchRecreateIndexDetail"], vm.SearchMessageDetail);
            Assert.Equal(vm.Text["Reindex"], vm.SearchActionLabel);
            Assert.True(vm.ShowIndexWarning);
            Assert.False(vm.CanSearch);
            source.Build = (_, _, _, _) => Task.FromResult(new IndexingOutcome(IndexingStatus.Indexed, ready.Document, []));
            await vm.SearchActionCommand.ExecuteAsync(null);
            Assert.True(source.LastRequest?.Force);
            Assert.True(vm.CanSearch);

            vm.SelectedDocument = vm.VisibleDocuments.Single(row => row.Name == "stale.txt");
            Assert.False(vm.CanSearch);
            Assert.False(vm.ShowSearchResults);
            Assert.Equal(vm.Text["StaleBanner"], vm.Card?.Warning);
            Assert.True(vm.Card?.ShowWarningAction);

            SelectFirst(vm);
            source.Items = source.Items.RemoveAll(item => item.Document.DocumentId == ready.Document.DocumentId);
            await SubmitAsync(new SearchOutcome(SearchStatus.DocumentNotFound));
            Assert.Equal(vm.Text["SearchDocumentMissing"], vm.StatusMessage);
            Assert.DoesNotContain(vm.VisibleDocuments, row => row.Id == ready.Document.DocumentId);
            Assert.False(vm.HasResults);

            async Task SubmitAsync(SearchOutcome outcome)
            {
                fake.Respond = (_, _) => Task.FromResult(outcome);
                vm.QueryText = "synthetic input";
                vm.SubmitQuery();
                await vm.FinishPendingWorkAsync().WaitAsync(WaitTimeout, Token);
            }
        });
    }

    [Fact]
    public async Task Search_IndexNotReadyWithMissingSource_ShowsRecoveryDetailWithoutAction()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var ready = source.Items[0].Document;
        var fake = new FakeSearch
        {
            Respond = (_, _) => Task.FromResult(new SearchOutcome(SearchStatus.IndexNotReady,
                Document: ready with { IndexState = IndexState.Stale }))
        };
        using var host = CreateHost(data, source, fake);

        await InWindowAsync(host, async (_, vm) =>
        {
            SelectFirst(vm);
            File.Delete(ready.FilePath);
            vm.QueryText = "synthetic input";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();

            Assert.True(vm.ShowSourceMissing);
            Assert.True(vm.ShowIndexWarning);
            Assert.Equal("The source file is unavailable. Rebuild the index when the file is available again.", vm.SearchMessageDetail);
            Assert.Null(vm.SearchActionLabel);

            vm.SetLanguageCommand.Execute(AppLanguage.Ru);
            Assert.Equal("Исходный файл недоступен. Пересоздайте индекс, когда файл снова будет доступен.", vm.SearchMessageDetail);
        });
    }

    [Fact]
    [Trait("AC", "AC-08")]
    [Trait("AC", "AC-09")]
    public async Task Navigate_KeyboardAndExplanationClick_SelectsAndKeepsRowsVisibleAtBothWidths()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var rows = Enumerable.Range(0, 20).Select(i => NewResult($"Calibration procedure {i}.", i, [new(0, 11)])).ToArray();
        var fake = new FakeSearch { Respond = (_, _) => Task.FromResult(Success(rows)) };
        using var host = CreateHost(data, source, fake);

        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            Press(window, Key.F, PhysicalKey.F, Modifier);
            window.KeyTextInput("calibration");
            Press(window, Key.M, PhysicalKey.M, Modifier);
            await UntilAsync(() => vm.HasResults);
            Assert.True(vm.SearchExact);
            Assert.Equal(rows, vm.Results.Select(row => row.Result));
            Assert.True(vm.ShowPreviewPrompt);

            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.Same(vm.Results[0], vm.SelectedResult);
            Press(window, Key.E, PhysicalKey.E, Modifier);
            Assert.True(vm.Results[0].ShowExplanation);
            var view = ResultsView(window);
            Assert.Equal("Search results", AutomationProperties.GetName(view.ResultsList));
            var preview = Find<HighlightedText>(view, "PreviewText");
            Dispatcher.UIThread.RunJobs();
            Assert.Same(rows[0], preview.Result);
            Assert.Equal(rows[0].Text, string.Concat(preview.Inlines!.OfType<Run>().Select(run => run.Text)));
            Assert.Equal("Calibration", Assert.Single(preview.Inlines!.OfType<Run>(), run => run.Background is not null).Text);

            var first = Assert.IsType<ListBoxItem>(view.ResultsList.ContainerFromIndex(0));
            var toggle = Assert.Single(first.GetVisualDescendants().OfType<Button>());
            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.Same(vm.Results[1], vm.SelectedResult);
            Assert.False(vm.Results[0].ExplanationOpen);
            Assert.False(vm.Results[1].ShowExplanation);
            Press(window, Key.Up, PhysicalKey.ArrowUp);
            Assert.Same(vm.Results[0], vm.SelectedResult);
            Assert.False(vm.Results[0].ShowExplanation);
            Press(window, Key.E, PhysicalKey.E, Modifier);
            Assert.True(vm.Results[0].ShowExplanation);
            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Click(window, toggle);
            Assert.Same(vm.Results[0], vm.SelectedResult);
            Assert.True(vm.Results[0].ShowExplanation);
            Click(window, toggle);
            Assert.False(vm.Results[0].ShowExplanation);
            Assert.Equal(1, Grid.GetColumn(Find<Border>(view, "PreviewColumn")));

            window.Width = 960;
            await UntilAsync(() => Grid.GetRow(Find<Border>(view, "PreviewColumn")) == 1);
            Assert.Equal(0, Grid.GetColumn(Find<Border>(view, "PreviewColumn")));
            Press(window, Key.F, PhysicalKey.F, Modifier);
            for (int i = 1; i < rows.Length; i++)
            {
                Press(window, Key.Down, PhysicalKey.ArrowDown);
            }
            await UntilAsync(() => view.ResultsList.ContainerFromIndex(rows.Length - 1) is not null);
            Assert.Same(rows[^1], vm.SelectedResult?.Result);
            Assert.Null(view.ResultsList.ContainerFromIndex(0));
            Press(window, Key.Up, PhysicalKey.ArrowUp);
            Assert.Same(rows[^2], vm.SelectedResult?.Result);
            Press(window, Key.Escape, PhysicalKey.Escape);
            Assert.Empty(vm.QueryText);
            Assert.Empty(vm.Results);
            Assert.Null(vm.SelectedResult);
        });
    }

    [Fact]
    public async Task Search_TwoHundredResults_KeepsDispatcherWithinLatencyBudget()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var response = Success([.. Enumerable.Range(0, 200).Select(i => NewResult($"Calibration {i}", i))]);
        var fake = new FakeSearch();
        using var host = CreateHost(data, source, fake);

        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "warmup";
            vm.SubmitQuery();
            var list = ResultsView(window).ResultsList;
            await UntilAsync(() => vm.HasResults && RowIsArranged(0));
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var scrolled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.Respond = async (_, token) =>
            {
                Assert.False(Dispatcher.UIThread.CheckAccess());
                await release.Task.WaitAsync(token);
                return response;
            };
            vm.QueryText = "calibration";
            vm.SubmitQuery();
            try
            {
                await UntilAsync(() => fake.Searches.Count == 2);
                var sampling = Task.Run(async () =>
                {
                    var values = new List<double>();
                    while (values.Count < 45 || !scrolled.Task.IsCompleted)
                    {
                        long start = Stopwatch.GetTimestamp();
                        values.Add(await Dispatcher.UIThread.InvokeAsync(() => Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                            DispatcherPriority.Background, Token));
                        if (values.Count == 5)
                        {
                            release.TrySetResult();
                        }

                        await Task.Delay(23, Token);
                    }

                    return values.Order().ToArray();
                }, Token);

                await UntilAsync(() => vm.Results.Count == 200 && RowIsArranged(0));
                foreach (int index in LatencyScrollIndices)
                {
                    list.ScrollIntoView(index);
                    await UntilAsync(() => RowIsArranged(index));
                }

                scrolled.TrySetResult();
                var latencies = await sampling.WaitAsync(WaitTimeout, Token);
                double p95 = latencies[(int)Math.Ceiling(latencies.Length * 0.95) - 1];
                double maximum = latencies[^1];
                output.WriteLine(FormattableString.Invariant($"Search dispatcher latency: p95={p95:F2} ms, max={maximum:F2} ms"));
                Assert.InRange(p95, 0, 100);
                Assert.InRange(maximum, 0, 250);
            }
            finally
            {
                release.TrySetResult();
                scrolled.TrySetResult();
            }

            bool RowIsArranged(int index) => list.ContainerFromIndex(index) is ListBoxItem
                { IsArrangeValid: true, Bounds.Height: > 0 } row && ReferenceEquals(row.Content, vm.Results[index]);
        });
    }

    private async Task InWindowAsync(IHost host, Func<MainWindow, MainWindowViewModel, Task> test, AppSettings? settings = null)
    {
        await host.Services.GetRequiredService<ISettingsStore>().SaveAsync(settings ?? new(Language: AppLanguage.En), Token);
        await fixture.RunInWindowAsync(host, test, cancellationToken: Token);
    }

    private static IHost CreateHost(TestData data, TestDocumentService source, FakeSearch search, TimeProvider? clock = null,
        Action<IServiceCollection>? configure = null) =>
        DesktopHost.Build(new(data.Path), services =>
        {
            services.AddSingleton<IDocumentService>(source);
            services.AddSingleton<IFragmentService>(new PreviewReader());
            services.AddSingleton<ISearchService>(provider =>
            {
                search.History = provider.GetRequiredService<IQueryHistory>();
                return search;
            });
            if (clock is not null)
            {
                services.AddSingleton(clock);
            }
            configure?.Invoke(services);
        });

    private static async Task<TestDocumentService> CreateSourceAsync(TestData data, params string[] names)
    {
        var items = ImmutableArray.CreateBuilder<DocumentListItem>();
        foreach (var name in names.Length == 0 ? ["sample.txt"] : names)
        {
            string path = Path.Combine(data.Path, name);
            await File.WriteAllTextAsync(path, "Synthetic calibration record.", Token);
            items.Add(TestDocumentService.Item(path));
        }

        return new TestDocumentService { Items = items.ToImmutable() };
    }

    private static void SelectFirst(MainWindowViewModel vm) =>
        vm.SelectedDocument = vm.VisibleDocuments.OrderBy(row => row.Name, StringComparer.Ordinal).First();

    private static SearchResultsView ResultsView(MainWindow window) => Find<DocumentView>(window, "DocumentPage").ResultsView;

    private static TextBox SearchField(MainWindow window) => Find<TextBox>(Find<SearchToolbar>(window, "DocumentSearchToolbar"), "SearchField");

    private static T Find<T>(Control root, string name) where T : Control => Assert.IsType<T>(root.FindControl<T>(name));

    private static void Press(Window window, Key key, PhysicalKey physicalKey, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        Dispatcher.UIThread.RunJobs();
        window.KeyPress(key, modifiers, physicalKey, null);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Window window, Button button)
    {
        Dispatcher.UIThread.RunJobs();
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
        Assert.NotNull(point);
        window.MouseDown(point.Value, MouseButton.Left);
        window.MouseUp(point.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var timeout = Stopwatch.StartNew();
        while (!condition() && timeout.Elapsed < WaitTimeout)
        {
            await Task.Delay(10, Token);
        }

        Assert.True(condition(), "The UI did not reach the expected search state.");
    }

    private static SearchOutcome Success(params SearchResult[] results) =>
        new(SearchStatus.Succeeded, new([.. results], false, new(default, default, default, default, TimeSpan.FromMilliseconds(84))));

    private static SearchOutcome NoResults(params QueryNotice[] notices) =>
        new(SearchStatus.Succeeded, new([], true, new(default, default, default, default, TimeSpan.FromMilliseconds(84)), [.. notices]));

    private static SearchResult NewResult(string text, int id = 0, ImmutableArray<TextRange> highlights = default,
        RelevanceTier tier = RelevanceTier.High, MatchExplanation? explanation = null) =>
        new([id], text, new(0, text.Length), highlights, new(0, text.Length, lineStart: id + 1, lineEnd: id + 1),
            new([]), 10d / (id + 1), tier, explanation ?? new([], 0, 0, 0, 0, 0, 0, false, 0));

    private sealed record SearchCall(Guid DocumentId, SearchQuery Query, bool RecordHistory);

    private sealed class FakeSearch : ISearchService
    {
        public IQueryHistory History { get; set; } = null!;
        public ConcurrentQueue<SearchCall> Searches { get; } = new();
        public ConcurrentQueue<(Guid DocumentId, SearchQuery Query)> Recorded { get; } = new();
        public Func<SearchCall, CancellationToken, Task<SearchOutcome>> Respond { get; set; } =
            (_, _) => Task.FromResult(Success(NewResult("Synthetic result")));

        public Task<SearchOutcome> SearchAsync(Guid documentId, SearchQuery query, bool recordHistory, CancellationToken cancellationToken)
        {
            var call = new SearchCall(documentId, query, recordHistory);
            Searches.Enqueue(call);
            return Respond(call, cancellationToken);
        }

        public async Task RecordHistoryAsync(Guid documentId, SearchQuery query, CancellationToken cancellationToken)
        {
            await History.AddAsync(new(query.Text, query.Mode, documentId, DateTimeOffset.UtcNow), cancellationToken);
            Recorded.Enqueue((documentId, query));
        }
    }

    private sealed class ManualClock : TimeProvider, IDisposable
    {
        private long _milliseconds;
        private ManualTimer? _timer;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timer = new ManualTimer(callback, state, _milliseconds + (long)dueTime.TotalMilliseconds);
            return _timer;
        }

        public void Advance(long milliseconds)
        {
            _milliseconds += milliseconds;
            if (_timer is { } timer && timer.Due <= _milliseconds)
            {
                _timer = null;
                timer.Fire();
            }
        }

        public void Dispose() => _timer?.Dispose();

        private sealed class ManualTimer(TimerCallback callback, object? state, long due) : ITimer
        {
            private bool _disposed;
            public long Due => due;

            public void Fire()
            {
                if (!_disposed)
                {
                    callback(state);
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => _disposed = true;
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
