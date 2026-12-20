using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using Xunit;
using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class SearchResultsTests
{
    [Fact]
    public async Task Preview_RealRussianDocument_SearchesStepsAndCopiesIndexedFragments()
    {
        using var data = new TestData();
        using var host = DesktopHost.Build(new(data.Path));
        const string name = "Журнал измерений.txt";
        string path = Path.Combine(data.Path, name);
        const string line = "Перед приливом команда проверяет приборы, записывает измерения, сверяет номера и готовит журнал наблюдений.";
        string content = string.Join("\n", Enumerable.Range(1, 200)
            .Select(i => $"{i}. {line} {(i == 100 ? "Гидролокатор установлен на причале." : "")}"));
        await File.WriteAllTextAsync(path, content, Token);
        var fragments = host.Services.GetRequiredService<IFragmentService>();

        await InWindowAsync(host, async (window, vm) =>
        {
            await vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { path });
            var document = vm.OpenDocument!.Item!.Document;
            Assert.True(document.Stats!.FragmentCount >= 5);
            Press(window, Key.F, PhysicalKey.F, Modifier);
            window.KeyTextInput("гидролокатор");
            Press(window, Key.Enter, PhysicalKey.Enter);
            await UntilAsync(() => vm.HasResults);
            Press(window, Key.Down, PhysicalKey.ArrowDown);
            var row = Assert.IsType<ResultRow>(vm.SelectedResult);
            Assert.Contains("Гидролокатор", row.Result.Text);
            await vm.FinishPendingWorkAsync();

            var previous = Assert.IsType<PreviewPassage>(vm.PreviousPreview);
            var next = Assert.IsType<PreviewPassage>(vm.NextPreview);
            Assert.Equal((await fragments.GetFragmentAsync(document.DocumentId, row.Result.FragmentIds[0] - 1, Token)).Fragment?.Text,
                previous.Text);
            Assert.Equal((await fragments.GetFragmentAsync(document.DocumentId, row.Result.FragmentIds[^1] + 1, Token)).Fragment?.Text,
                next.Text);

            var view = ResultsView(window);
            Assert.True(Find<Button>(view, "CopyPreview").Focus());
            Press(window, Key.Right, PhysicalKey.ArrowRight, RawInputModifiers.Alt);
            await vm.FinishPendingWorkAsync();
            Assert.Equal(next, vm.SteppedPreview);
            Press(window, Key.C, PhysicalKey.C, Modifier | RawInputModifiers.Shift);
            await vm.FinishPendingWorkAsync();
            string newline = Environment.NewLine;
            Assert.Equal($"{next.Text.ReplaceLineEndings(newline)}{newline}{newline}{name} · {next.Location}",
                await window.Clipboard!.TryGetTextAsync());

            Press(window, Key.Left, PhysicalKey.ArrowLeft, RawInputModifiers.Alt);
            await vm.FinishPendingWorkAsync();
            Assert.Same(row, vm.SelectedResult);
            Assert.False(vm.CanReturnToResult);
            Assert.True(Find<HighlightedText>(view, "PreviewText").IsVisible);
            Assert.Same(row.Result, Find<HighlightedText>(view, "PreviewText").Result);
            Assert.Equal(previous, vm.PreviousPreview);
            Assert.Equal(next, vm.NextPreview);
        }, new(Language: AppLanguage.Ru, DefaultMode: SearchMode.Exact));
    }

    [Fact]
    [Trait("AC", "AC-09")]
    [Trait("AC", "AC-21")]
    [Trait("AC", "AC-22")]
    [Trait("AC", "AC-23")]
    public async Task Search_RealRussianDocument_HighlightsAndHonorsNegationExactModeAndNoResults()
    {
        using var data = new TestData();
        using var host = DesktopHost.Build(new(data.Path));
        string path = Path.Combine(data.Path, "Условия оплаты.txt");
        const string separator = "Команда проверяет оборудование, сверяет номера установок и оформляет журнал. ";
        string content = "Оплата счёта фиксируется в журнале. Платёж подтверждён бухгалтерией.\n\n" +
            string.Join("\n", Enumerable.Repeat(separator, 100)) +
            "\n\nОплата через эквайринг требует проверки терминала.";
        await File.WriteAllTextAsync(path, content, Token);
        var extractor = host.Services.GetServices<IDocumentExtractor>().Single(item => item.Format == FileFormat.Txt);
        var blocks = new List<string>();
        await using (var document = await extractor.ExtractAsync(path, null, Token))
        {
            await foreach (var block in document.ReadBlocksAsync(Token))
            {
                blocks.Add(block.Text);
            }
        }

        string extracted = string.Join('\n', blocks);

        await InWindowAsync(host, async (window, vm) =>
        {
            Assert.Contains(vm.Dictionaries, row => row.Label == "demo-payments.json");
            await vm.OpenDroppedFilesCommand.ExecuteAsync(new[] { path });
            Assert.True(vm.CanSearch);
            Press(window, Key.F, PhysicalKey.F, Modifier);
            var field = SearchField(window);
            window.KeyTextInput("оплата");
            await UntilAsync(() => vm.HasResults);
            Assert.Contains(vm.Results, row => row.Result.Explanation.ConceptMatches.Any(match => match.Kind == MatchKind.Synonym) ||
                row.Result.Highlights.Any(hit => row.Result.Text[hit.Start..hit.End] == "Платёж"));
            string[] marked = vm.Results.SelectMany(row => HighlightedText.Split(row.Result, new(0, row.Result.Text.Length)))
                .Where(part => part.Marked).Select(part => part.Text).ToArray();
            Assert.Contains("Оплата", marked);
            Assert.All(vm.Results, row =>
            {
                var location = row.Result.Location;
                Assert.Equal(extracted[(int)location.CharStart..(int)location.CharEnd], row.Result.Text);
            });
            Assert.Contains(vm.Results, row => row.Result.Text.Contains("эквайринг", StringComparison.Ordinal));

            field.Text = "оплата -эквайринг";
            await vm.FinishPendingWorkAsync();
            Assert.True(vm.HasResults);
            Assert.All(vm.Results, row => Assert.DoesNotContain("эквайринг", row.Result.Text, StringComparison.OrdinalIgnoreCase));

            Press(window, Key.M, PhysicalKey.M, Modifier);
            Assert.True(vm.SearchExact);
            field.Text = "оплта";
            Press(window, Key.Enter, PhysicalKey.Enter);
            await UntilAsync(() => vm.SearchMessageTitle == vm.Text["SearchNoResults"]);
            Assert.Empty(vm.Results);
            Assert.DoesNotContain(vm.SearchNotices, notice => notice.Text == vm.Text["SearchTypo"]);

            field.Text = "ксзфжыщ";
            await UntilAsync(() => vm.SearchMessageTitle == vm.Text["SearchNoResults"]);
            Assert.Empty(vm.Results);
            Assert.Equal(vm.Text["SearchLowerSensitivity"], vm.SearchActionLabel);
        });
    }
}
