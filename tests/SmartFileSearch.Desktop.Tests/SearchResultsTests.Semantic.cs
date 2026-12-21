using Avalonia.Controls;
using Avalonia.VisualTree;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Documents;
using Xunit;
using static SmartFileSearch.Desktop.Tests.HeadlessFixture;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class SearchResultsTests
{
    [Fact]
    [Trait("AC", "AC-S4")]
    public async Task SemanticIndex_CpuFallback_AsksBeforeBuildingAndHonorsDecline()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        source.BuildSemantic = (_, _) => Task.FromResult<SmartFileSearch.Application.Indexing.SemanticIndexOutcome?>(
            new(false, TimeSpan.Zero, 0, 0) { NeedsCpuApproval = source.CpuAllowed != true });
        using var host = CreateHost(data, source, new FakeSearch());
        await InWindowAsync(host, async (_, vm) =>
        {
            SelectFirst(vm);
            await vm.FinishPendingWorkAsync();
            Assert.True(vm.ShowCpuPrompt);
            Assert.False(source.CpuAllowed);
            vm.ApproveCpuCommand.Execute(null);
            await vm.FinishPendingWorkAsync();
            Assert.True(source.CpuAllowed);
            Assert.False(vm.ShowCpuPrompt);
            vm.SetCpuIndexingCommand.Execute(CpuIndexing.Never);
            await vm.FinishPendingWorkAsync();
            Assert.False(source.CpuAllowed);
            Assert.False(vm.ShowCpuPrompt);
        });
    }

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
            progress?.Report(new(IndexingStage.Indexing, 0.4) { IsSemantic = true, EstimatedRemaining = TimeSpan.FromMinutes(17) });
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
            Assert.Contains("17", status.Text, StringComparison.Ordinal);
            SaveFollowup(window, $"eta-{theme}-{language}");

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
            vm.OpenSettingsCommand.Execute(null);
            var settings = Find<SettingsView>(window, "SettingsPage");
            var ask = Find<RadioButton>(settings, "SetCpuAsk");
            Assert.True(ask.IsChecked);
            ask.BringIntoView();
            await Task.Delay(100, Token);
            SaveFollowup(window, $"cpu-{theme}-{language}");
            vm.SetCpuIndexingCommand.Execute(CpuIndexing.Never);
            Assert.True(vm.CpuNever);
        }, new(Language: language, Theme: theme));
    }
}
