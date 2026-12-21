using Avalonia.Controls;
using Avalonia.VisualTree;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Documents;
using Xunit;
using static SmartFileSearch.Desktop.Tests.HeadlessFixture;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class SearchResultsTests
{
    [Theory]
    [Trait("AC", "AC-S4")]
    [Trait("AC", "AC-S5")]
    [InlineData(AppLanguage.En, AppTheme.Light, "Semantic index", "Found by meaning")]
    [InlineData(AppLanguage.En, AppTheme.Dark, "Semantic index", "Found by meaning")]
    [InlineData(AppLanguage.Ru, AppTheme.Light, "Смысловой индекс", "Найдено по смыслу")]
    [InlineData(AppLanguage.Ru, AppTheme.Dark, "Смысловой индекс", "Найдено по смыслу")]
    public async Task SemanticIndex_BuildInProgress_ShowsStatusAndLocalizedResultMarker(
        AppLanguage language, AppTheme theme, string progressLabel, string resultLabel)
    {
        using var data = new TestData();
        using var clock = new ManualClock();
        var source = await CreateSourceAsync(data);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.BuildSemantic = async (progress, token) =>
        {
            progress?.Report(new(IndexingStage.Indexing, 0.4) { IsSemantic = true });
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return null;
            }
            finally
            {
                cancelled.TrySetResult();
            }
        };
        var semantic = NewResult("Turn the spigot.") with { SemanticOnly = true };
        var search = new FakeSearch { Respond = (_, _) => Task.FromResult(Success(semantic)) };
        using var host = CreateHost(data, source, search, clock);
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            await UntilAsync(() => vm.ShowSemanticIndexProgress);
            var status = Find<TextBlock>(Find<DocumentView>(window, "DocumentPage"), "SemanticIndexStatus");
            Assert.StartsWith(progressLabel, status.Text, StringComparison.Ordinal);
            Assert.Contains("40", status.Text, StringComparison.Ordinal);
            Assert.True(status.IsVisible);

            vm.QueryText = "Rotate the valve";
            clock.Advance(250);
            await UntilAsync(() => vm.HasResults);
            Assert.False(cancelled.Task.IsCompleted);
            Assert.Equal(resultLabel, Assert.Single(vm.Results).SemanticLabel);
            await UntilAsync(() => ResultsView(window).GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.IsVisible && text.Text == resultLabel));

            vm.OpenStartCommand.Execute(null);
            await cancelled.Task.WaitAsync(Token);
            Assert.False(vm.ShowSemanticIndexProgress);
        }, new(Language: language, Theme: theme));
    }
}
