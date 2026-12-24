using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Search;
using Xunit;
using Progress = SmartFileSearch.Application.Indexing.IndexingProgress;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class SearchResultsTests
{
    private static readonly string[] NeighbourPassageNames = ["PreviousPassage", "NextPassage"];
    private static readonly int[] G4Widths = [1280, 960];

    [Fact]
    public async Task Render_G4SmokeScreensInEverySizeLanguageAndTheme_SavesPngs()
    {
        using var data = new TestData();
        const string name = "Operations handbook.pdf";
        string path = Path.Combine(data.Path, name);
        var ready = TestDocumentService.Item(path);
        var source = new TestDocumentService();
        var search = new FakeSearch();
        var fragments = MakeFragments(ready.Document.DocumentId, 5);
        using var host = CreateHost(data, source, search,
            configure: services => services.AddSingleton<IFragmentService>(ReaderFor(fragments)));
        string directory = Path.Combine(TestData.RepositoryRoot, "artifacts", "g4-screenshots");
        Directory.CreateDirectory(directory);

        await InWindowAsync(host, async (window, vm) =>
        {
            foreach (var (theme, themeName) in new[] { (AppTheme.Light, "light"), (AppTheme.Dark, "dark") })
            {
                vm.SetThemeCommand.Execute(theme);
                foreach (var (language, lang) in new[] { (AppLanguage.Ru, "ru"), (AppLanguage.En, "en") })
                {
                    await File.WriteAllTextAsync(path, "Synthetic screenshot input.", Token);
                    vm.SetLanguageCommand.Execute(language);
                    vm.OpenStartCommand.Execute(null);
                    vm.AskClearCommand.Execute(null);
                    await vm.ClearHistoryCommand.ExecuteAsync(null);
                    Assert.True(vm.ShowStart);
                    Assert.Empty(vm.RecentQueries);
                    await CaptureAsync("start");

                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    source.Build = async (_, _, progress, token) =>
                    {
                        progress!.Report(new Progress(IndexingStage.Extracting, 0.46)
                            { ProcessedUnits = 712, TotalUnits = 1540, Unit = IndexingUnit.Pages });
                        await release.Task.WaitAsync(token);
                        return new(IndexingStatus.Indexed, ready.Document, []);
                    };
                    var indexing = vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { path });
                    try
                    {
                        await UntilAsync(() => vm.ShowProgress && vm.ProgressDisplay?.Fraction == 0.46);
                        await CaptureAsync("indexing");
                    }
                    finally
                    {
                        release.TrySetResult();
                        await indexing;
                    }

                    bool ru = language == AppLanguage.Ru;
                    string term = ru ? "оплата" : "payment";
                    string refund = ru ? "возврат" : "refund";
                    string heading = ru ? "Сверка платежей" : "Payment reconciliation";
                    string[] passages = ru
                        ? ["Перед закрытием смены сотрудник сверяет записи за день.",
                            "После закрытия смены оплата сверяется с журналом. Если требуется возврат, сотрудник регистрирует заявку.",
                            "Сохраните чек и приложите его к отчёту по итогам сверки."]
                        : ["Before the end of the shift, check the records for the day.",
                            "After the shift closes, payment entries are checked against the ledger. For a refund, log a request.",
                            "Keep the receipt and attach it to the reconciliation report."];
                    for (int i = 0; i < passages.Length; i++)
                    {
                        int page = 11 + i;
                        fragments[i] = fragments[i] with
                        {
                            Text = passages[i],
                            Location = new(0, passages[i].Length, page, page),
                            SectionPath = new([heading])
                        };
                    }

                    var explanation = new MatchExplanation(
                        [new(0, term, term, MatchKind.Exact, 0.6), new(1, refund, refund, MatchKind.Exact, 0.3)],
                        0, 0, 0, 0.2, 0.1, 0, false, 0);
                    var result = NewResult(passages[1], 1, Hits(passages[1], term, refund), explanation: explanation) with
                    {
                        Location = fragments[1].Location,
                        SectionPath = fragments[1].SectionPath
                    };
                    var response = Success(result, NewResult(passages[2], 2, tier: RelevanceTier.Medium) with
                    {
                        Location = fragments[2].Location,
                        SectionPath = fragments[2].SectionPath
                    });
                    vm.ChangeSearchModeCommand.Execute(SearchMode.Exact);
                    await ShowResultsAsync(vm, search, NoResults(), refund);
                    vm.ChangeSearchModeCommand.Execute(SearchMode.Smart);
                    await ShowResultsAsync(vm, search, response, term);
                    Assert.Equal(2, vm.RecentQueries.Count);
                    Assert.Contains(vm.RecentQueries, query => query.Query == refund && query.Mode == SearchMode.Exact);
                    Assert.Contains(vm.RecentQueries, query => query.Query == term && query.Mode == SearchMode.Smart);
                    vm.ToggleExplanationCommand.Execute(vm.Results[0]);
                    await vm.FinishPendingWorkAsync();
                    Assert.True(vm.Results[0].ShowExplanation);
                    Assert.Equal(passages[0], vm.PreviousPreview?.Text);
                    Assert.Equal(passages[2], vm.NextPreview?.Text);
                    var resultsView = ResultsView(window);
                    Assert.True(Avalonia.Application.Current!.TryGetResource("Muted", window.ActualThemeVariant, out var resource));
                    var muted = Assert.IsAssignableFrom<ISolidColorBrush>(resource);
                    foreach (string neighbour in NeighbourPassageNames)
                    {
                        var block = Assert.IsType<CopyTextBlock>(Find<StackPanel>(resultsView, neighbour).Children[1]);
                        Assert.Equal(muted.Color, Assert.IsAssignableFrom<ISolidColorBrush>(block.Foreground).Color);
                    }
                    var exactRow = await Dispatcher.UIThread.InvokeAsync(() => Find<StackPanel>(window, "RecentSearches")
                        .GetVisualDescendants().OfType<Button>()
                        .Single(button => button.DataContext is RecentQueryRow row && row.Item.Query == refund),
                        DispatcherPriority.Background);
                    Assert.Contains(exactRow.GetVisualDescendants().OfType<TextBlock>(),
                        tag => tag.IsEffectivelyVisible && tag.Text == vm.Text["Exact"]);
                    await CaptureAsync("results");

                    await ShowResultsAsync(vm, search, NoResults(), ru ? "сдвиг фазы" : "phase shift");
                    Assert.Equal(vm.Text["SearchNoResults"], vm.SearchMessageTitle);
                    await CaptureAsync("no-results");

                    await ShowResultsAsync(vm, search, response with
                    {
                        Response = response.Response! with { Notices = [new(QueryNoticeCode.Truncated, ["64"])] }
                    }, string.Join(' ', Enumerable.Repeat(heading, 40)));
                    Assert.True(Assert.Single(vm.SearchNotices).IsBanner);
                    await CaptureAsync("truncated-query");

                    File.Delete(path);
                    await ShowResultsAsync(vm, search, response, term);
                    vm.SelectedResult = vm.Results[0];
                    await vm.FinishPendingWorkAsync();
                    Assert.True(vm.ShowSourceMissing);
                    Assert.False(Find<Button>(resultsView, "OpenSource").IsEffectivelyEnabled);
                    await CaptureAsync("source-missing");

                    await File.WriteAllTextAsync(path, "Synthetic screenshot input.", Token);
                    await ShowResultsAsync(vm, search, new(SearchStatus.IndexNotReady), term);
                    Assert.Equal(vm.Text["SearchRecreateIndex"], vm.SearchMessageTitle);
                    Assert.True(vm.ShowIndexWarning);
                    await CaptureAsync("index-not-ready");

                    vm.OpenSettingsCommand.Execute(null);
                    Assert.True(vm.ShowSettings);
                    var settings = Find<SettingsView>(window, "SettingsPage");
                    Find<ScrollViewer>(settings, "SettingsScroll").ScrollToHome();
                    await CaptureAsync("settings");
                    Find<ScrollViewer>(settings, "SettingsScroll").ScrollToEnd();
                    await CaptureAsync("settings-shortcuts");

                    async Task CaptureAsync(string state)
                    {
                        foreach (int width in G4Widths)
                        {
                            window.Width = width;
                            await UntilAsync(() => window.ClientSize.Width == width);
                            if (state == "results")
                            {
                                // Show both neighbours in the screenshot by scrolling back above the main passage.
                                Find<ScrollViewer>(ResultsView(window), "PreviewScroll").ScrollToHome();
                            }

                            Dispatcher.UIThread.RunJobs();
                            using var frame = window.CaptureRenderedFrame();
                            Assert.NotNull(frame);
                            Assert.Equal(new PixelSize(width, 800), frame.PixelSize);
                            frame.Save(Path.Combine(directory, $"{state}-{width}x800-{themeName}-{lang}.png"),
                                PngBitmapEncoderOptions.Default);
                        }
                    }
                }
            }
        });
    }
}
