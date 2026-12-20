using Avalonia.Headless;
using Avalonia.Input;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using Xunit;
using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class SearchResultsTests
{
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
