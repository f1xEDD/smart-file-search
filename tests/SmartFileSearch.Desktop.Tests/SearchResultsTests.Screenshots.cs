using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using Xunit;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class SearchResultsTests
{
    [Fact]
    public async Task Render_SearchStatesInEachLanguageAndTheme_CapturesSkiaFrames()
    {
        using var data = new TestData();
        const string name = "Payment Operations Handbook.pdf";
        var source = await CreateSourceAsync(data, name);
        var fake = new FakeSearch();
        using var host = CreateHost(data, source, fake);
        string directory = Path.Combine(TestData.RepositoryRoot, "artifacts", "t17-screenshots");
        Directory.CreateDirectory(directory);

        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            foreach (var (theme, themeName) in new[] { (AppTheme.Light, "light"), (AppTheme.Dark, "dark") })
            {
                vm.SetThemeCommand.Execute(theme);
                foreach (var (language, lang) in new[] { (AppLanguage.Ru, "ru"), (AppLanguage.En, "en") })
                {
                    vm.SetLanguageCommand.Execute(language);
                    bool ru = language == AppLanguage.Ru;
                    string term = ru ? "оплата" : "payment";
                    string phrase = ru ? "возврат" : "refund";
                    string heading = ru ? "Сверка платежей" : "Payment reconciliation";
                    string[] fragments = ru ?
                        [
                            "Для каждого подразделения назначается ответственный сотрудник.\n\n" +
                            "После закрытия смены оплата сверяется с журналом. Если требуется возврат, сотрудник регистрирует заявку " +
                            "и прикладывает чек к отчёту. Сверка завершается после проверки итогового остатка.",
                            "При отмене заказа возврат направляется на исходный счёт. Оплата по новому заказу проводится отдельно.",
                            "Оплата на терминале подтверждается квитанцией. Сохраните её до конца смены.",
                            "Если возврат не поступил, проверьте дату операции и номер заявки."
                        ] :
                        [
                            "Each department assigns an operator to reconcile the register.\n\n" +
                            "After the shift closes, payment entries are checked against the ledger. For a refund, " +
                            "log a request and attach the receipt to the report. Reconciliation ends after verification of the closing balance.",
                            "When an order is cancelled, the refund goes to the original account. A new order requires a separate payment.",
                            "A payment made at the terminal is confirmed by a receipt. Keep it until the shift closes.",
                            "If the refund has not arrived, check the transaction date and request number."
                        ];
                    var explanation = new MatchExplanation(
                        [new(0, term, term, MatchKind.Exact, 0.6), new(1, phrase, phrase, MatchKind.Exact, 0.3)],
                        0, 0, 0, 0.2, 0.1, 0, false, 0);
                    SearchResult[] rows = [.. fragments.Select((fragment, index) =>
                        NewResult(fragment, index, Hits(fragment, term, phrase),
                            index < 2 ? RelevanceTier.High : index == 2 ? RelevanceTier.Medium : RelevanceTier.Low,
                            explanation) with
                        {
                            Location = new SourceLocation(0, fragment.Length, 12 + index, 12 + index),
                            SectionPath = new([heading])
                        })];
                    var success = Success(rows);
                    string query = $"{term} {phrase}";
                    await SubmitAsync(query, success);
                    vm.ToggleExplanationCommand.Execute(vm.Results[0]);
                    Assert.True(vm.Results[0].ShowExplanation);
                    Capture("results", 1280);

                    await SubmitAsync(ru ? "неизвестный термин" : "unrecognized term", NoResults());
                    Assert.Equal(vm.Text["SearchNoResults"], vm.SearchMessageTitle);
                    Capture("no-results", 1280);

                    await SubmitAsync($"{query} {string.Join(' ', Enumerable.Repeat(heading, 40))}", success with
                    {
                        Response = success.Response! with { Notices = [new(QueryNoticeCode.Truncated, ["64"])] }
                    });
                    Assert.Single(vm.SearchNotices);
                    Capture("truncated-query", 1280);

                    await SubmitAsync(query, success);
                    vm.ToggleExplanationCommand.Execute(vm.Results[0]);
                    window.Width = 960;
                    await UntilAsync(() => Grid.GetRow(Find<Border>(ResultsView(window), "PreviewColumn")) == 1);
                    Capture("narrow", 960);
                    window.Width = 1280;
                    await UntilAsync(() => Grid.GetColumn(Find<Border>(ResultsView(window), "PreviewColumn")) == 1);

                    void Capture(string state, int width)
                    {
                        Dispatcher.UIThread.RunJobs();
                        using var frame = window.CaptureRenderedFrame();
                        Assert.NotNull(frame);
                        Assert.Equal(new PixelSize(width, 800), frame.PixelSize);
                        frame.Save(Path.Combine(directory, $"{state}-{themeName}-{lang}.png"), PngBitmapEncoderOptions.Default);
                    }
                }
            }

            async Task SubmitAsync(string text, SearchOutcome outcome)
            {
                fake.Respond = (_, _) => Task.FromResult(outcome);
                vm.QueryText = text;
                vm.SubmitQuery();
                await vm.FinishPendingWorkAsync();
            }
        });
    }

    private static ImmutableArray<TextRange> Hits(string text, params string[] terms) =>
        [.. terms.Select(term => (Term: term, Start: text.IndexOf(term, StringComparison.OrdinalIgnoreCase)))
            .Where(item => item.Start >= 0)
            .OrderBy(item => item.Start)
            .Select(item => new TextRange(item.Start, item.Start + item.Term.Length))];
}
