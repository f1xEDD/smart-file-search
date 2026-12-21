using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Answers;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Answers;
using SmartFileSearch.Core.Search;
using Xunit;
using static SmartFileSearch.Desktop.Tests.HeadlessFixture;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class SearchResultsTests
{
    [Fact]
    [Trait("AC", "AC-A1")]
    public async Task Answer_LiveSearchThenEnter_StreamsAndCitationOpensPreview()
    {
        using var data = new TestData();
        using var clock = new ManualClock();
        var source = await CreateSourceAsync(data);
        var result = NewResult("The calibration sensor is in bay A.");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAnswers
        {
            Release = release,
            Result = Final(AnswerOutcome.Completed) with { Text = "Bay A [1].", Citations = [new(1, result)] }
        };
        var search = new FakeSearch { Respond = (_, _) => Task.FromResult(Success(result)) };
        using var host = CreateHost(data, source, search, clock, services => services.AddSingleton<IAnswerService>(fake));
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            Press(window, Key.F, PhysicalKey.F, Modifier);
            var field = SearchField(window);
            Assert.True(field.IsFocused);
            field.Text = "Where is the sensor?";
            clock.Advance(250);
            await UntilAsync(() => vm.HasResults);
            Assert.Equal(0, fake.Calls);
            var view = ResultsView(window);
            Assert.False(Find<Border>(view, "AnswerBlock").IsVisible);

            Press(window, Key.Enter, PhysicalKey.Enter);
            await UntilAsync(() => vm.AnswerText == "Bay A");
            Assert.True(Find<Border>(view, "AnswerBlock").IsVisible);
            Assert.True(Find<Button>(view, "CancelAnswerButton").IsVisible);
            Assert.False(fake.RanOnUiThread);
            release.TrySetResult();
            await vm.FinishPendingWorkAsync();
            Assert.Equal("Bay A [1].", vm.AnswerText);
            var body = Find<AnswerBody>(view, "AnswerTextBody");
            Dispatcher.UIThread.RunJobs();
            var citation = Assert.Single(body.GetVisualDescendants().OfType<Button>());
            Click(window, citation);
            await UntilAsync(() => vm.SelectedResult is not null);
            Assert.Same(result, vm.SelectedResult!.Result);
            Assert.True(Find<HighlightedText>(view, "PreviewText").IsVisible);
        });
    }

    [Theory]
    [Trait("AC", "AC-A1")]
    [InlineData(AppLanguage.En, AppTheme.Light, "No exact answer — closest in the document")]
    [InlineData(AppLanguage.En, AppTheme.Dark, "No exact answer — closest in the document")]
    [InlineData(AppLanguage.Ru, AppTheme.Light, "Точного ответа нет — ближайшее в документе")]
    [InlineData(AppLanguage.Ru, AppTheme.Dark, "Точного ответа нет — ближайшее в документе")]
    public async Task Answer_Partial_LocalizesLabelAndOpensCitation(AppLanguage language, AppTheme theme, string expected)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var result = NewResult("Check the calibration panel.");
        var fake = new FakeAnswers
        {
            Result = Final(AnswerOutcome.Partial) with { Text = "No diagram. Check the panel [1].", Citations = [new(1, result)] }
        };
        var search = new FakeSearch { Respond = (_, _) => Task.FromResult(Success(result)) };
        using var host = CreateHost(data, source, search, configure: services => services.AddSingleton<IAnswerService>(fake));
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "calibration";
            vm.RequestAnswerCommand.Execute(null);
            await vm.FinishPendingWorkAsync();
            var view = ResultsView(window);
            var state = Find<TextBlock>(view, "AnswerState");
            Assert.True(state.IsVisible);
            Assert.Equal(expected, state.Text);
            Assert.Equal(fake.Result.Text, vm.AnswerText);
            Assert.False(Find<TextBlock>(view, "AnswerRephraseHint").IsVisible);
            Assert.False(Find<TextBlock>(view, "AnswerWarning").IsVisible);
            Assert.False(Find<AnswerBody>(view, "AnswerSearchedSources").IsVisible);
            Dispatcher.UIThread.RunJobs();
            var body = Find<AnswerBody>(view, "AnswerTextBody");
            Click(window, Assert.Single(body.GetVisualDescendants().OfType<Button>()));
            await UntilAsync(() => vm.SelectedResult?.Result == result);
            Assert.True(Find<HighlightedText>(view, "PreviewText").IsVisible);
        }, new(Language: language, Theme: theme));
    }

    [Theory]
    [Trait("AC", "AC-A2")]
    [InlineData(AppLanguage.En, "No answer found in the document", "Try rephrasing the question")]
    [InlineData(AppLanguage.Ru, "В документе ответа не найдено", "Попробуйте переформулировать вопрос")]
    public async Task Answer_NoAnswer_LocalizesStateAndLinksSearchedSources(AppLanguage language, string expected, string hint)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var first = NewResult("Check the calibration panel.", 0);
        var second = NewResult("Save the calibration settings.", 1);
        var fake = new FakeAnswers { Result = Final(AnswerOutcome.NoAnswer) with { SearchedSources = [new(1, first), new(2, second)] } };
        var search = new FakeSearch { Respond = (_, _) => Task.FromResult(Success(first, second)) };
        using var host = CreateHost(data, source, search, configure: services => services.AddSingleton<IAnswerService>(fake));
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "calibration";
            vm.RequestAnswerCommand.Execute(null);
            await vm.FinishPendingWorkAsync();
            var view = ResultsView(window);
            var state = Find<TextBlock>(view, "AnswerState");
            Assert.True(state.IsVisible);
            Assert.Equal(expected, state.Text);
            Assert.Empty(vm.AnswerText);
            var rephrase = Find<TextBlock>(view, "AnswerRephraseHint");
            Assert.True(rephrase.IsVisible);
            Assert.Equal(hint, rephrase.Text);
            var links = Find<AnswerBody>(view, "AnswerSearchedSources");
            Assert.True(links.IsVisible);
            Dispatcher.UIThread.RunJobs();
            var buttons = links.GetVisualDescendants().OfType<Button>().ToArray();
            Assert.Equal(["[1]", "[2]"], buttons.Select(button => button.Content));
            Click(window, buttons[1]);
            await UntilAsync(() => vm.SelectedResult?.Result == second);
            Assert.True(Find<HighlightedText>(view, "PreviewText").IsVisible);
        }, new(Language: language));
    }

    [Fact]
    [Trait("AC", "AC-A1")]
    public async Task Answer_ToolbarSensitivityOverridesDefault_PassesCurrentSensitivityToService()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var fake = new FakeAnswers();
        using var host = CreateHost(data, source, new FakeSearch(),
            configure: services => services.AddSingleton<IAnswerService>(fake));
        await InWindowAsync(host, async (_, vm) =>
        {
            SelectFirst(vm);
            Assert.True(vm.IsDetailedAnswer);
            vm.SetAnswerLengthCommand.Execute(AnswerLength.Brief);
            Assert.True(vm.IsBriefAnswer);
            vm.ChangeSearchSensitivityCommand.Execute(SearchSensitivity.High);
            vm.QueryText = "Calibration";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();

            Assert.Equal(SearchSensitivity.High, fake.Sensitivity);
            Assert.Equal(AnswerLength.Brief, fake.Length);
        }, new(DefaultSensitivity: SearchSensitivity.Low));
    }

    [Theory]
    [Trait("AC", "AC-A3")]
    [InlineData(ModelStatus.LoadFailed, "AnswerModelFailed")]
    [InlineData(ModelStatus.Missing, "AnswerModelMissing")]
    public async Task Answer_ModelBecomesUnavailableDuringGeneration_HidesAnswerAndShowsStatus(ModelStatus status, string message)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeAnswers
        {
            Release = release,
            Result = Final(AnswerOutcome.ModelUnavailable) with { ModelStatus = status, Backend = null }
        };
        using var host = CreateHost(data, source, new FakeSearch(),
            configure: services => services.AddSingleton<IAnswerService>(fake));
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "Calibration";
            vm.SubmitQuery();
            await UntilAsync(() => vm.AnswerText == "Bay A");
            Assert.True(vm.CanAskAnswer);
            release.TrySetResult();
            await vm.FinishPendingWorkAsync();

            Assert.False(vm.CanAskAnswer);
            Assert.False(Find<Border>(ResultsView(window), "AnswerBlock").IsVisible);
            Assert.Equal(vm.Text[message], vm.AnswerModelMessage);
            Assert.Equal(message, vm.StatusKey);
            Assert.True(vm.HasResults);
            vm.OpenSettingsCommand.Execute(null);
            await vm.FinishPendingWorkAsync();
            Assert.Equal(1, fake.Resets);
            Assert.Equal(vm.Text["AnswerModelReady"], vm.AnswerModelMessage);
        });
    }

    [Fact]
    [Trait("AC", "A-8")]
    public async Task Answer_SettingTurnsOff_UnloadsTheModelAndClearsTheAnswer()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var fake = new FakeAnswers { Result = Final(AnswerOutcome.Completed) with { Text = "Bay A." } };
        using var host = CreateHost(data, source, new FakeSearch(),
            configure: services => services.AddSingleton<IAnswerService>(fake));
        await InWindowAsync(host, async (_, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "Calibration";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();
            Assert.Equal("Bay A.", vm.AnswerText);

            vm.AnswersEnabled = false;
            await vm.FinishPendingWorkAsync();

            Assert.Equal(1, fake.Unloads);
            Assert.False(vm.ShowAnswerBlock);
            Assert.Empty(vm.AnswerText);
        });
    }

    [Theory]
    [Trait("AC", "AC-A4")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Answer_EscapeOrNewQuery_CancelsWithoutBlockingUi(bool escape)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var fake = new FakeAnswers { Release = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var host = CreateHost(data, source, new FakeSearch(), configure: services => services.AddSingleton<IAnswerService>(fake));
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            Press(window, Key.F, PhysicalKey.F, Modifier);
            Assert.True(SearchField(window).IsFocused);
            vm.QueryText = "First question?";
            Press(window, Key.Enter, PhysicalKey.Enter);
            await UntilAsync(() => vm.AnswerText == "Bay A");
            await Dispatcher.UIThread.InvokeAsync(() => Assert.True(vm.GeneratingAnswer), DispatcherPriority.Background);
            if (escape)
            {
                Press(window, Key.Escape, PhysicalKey.Escape);
                Assert.Equal("First question?", vm.QueryText);
            }
            else
            {
                vm.QueryText = "Second question?";
            }
            await fake.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(1), Token);
            Assert.False(vm.GeneratingAnswer);
            Assert.False(Find<Border>(ResultsView(window), "AnswerBlock").IsVisible);
            Assert.Equal(1, fake.Calls);
        });
    }

    [Theory]
    [Trait("AC", "AC-A3")]
    [InlineData(ModelStatus.Missing, true)]
    [InlineData(ModelStatus.Invalid, true)]
    [InlineData(ModelStatus.Ready, false)]
    public async Task Answer_UnavailableOrDisabled_HidesAnswerButKeepsSearch(ModelStatus status, bool enabled)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var fake = new FakeAnswers { Model = status };
        using var host = CreateHost(data, source, new FakeSearch(), configure: services => services.AddSingleton<IAnswerService>(fake));
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "Calibration";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();
            Assert.True(vm.HasResults);
            Assert.False(Find<Border>(ResultsView(window), "AnswerBlock").IsVisible);
            Assert.False(vm.CanAskAnswer);
            Assert.Equal(0, fake.Calls);
            if (status != ModelStatus.Ready)
            {
                Assert.Equal(vm.Text["AnswerModelMissing"], vm.AnswerModelMessage);
                var hint = Find<Grid>(ResultsView(window), "ModelHint");
                Assert.True(hint.IsVisible);
                Click(window, Find<Button>(ResultsView(window), "DismissModels"));
                Assert.False(hint.IsVisible);
                Assert.True(Find<Button>(Find<SettingsView>(window, "SettingsPage"), "InstallModels").IsVisible);
            }
        }, new(Language: AppLanguage.En, AnswersEnabled: enabled));
    }

    [Theory]
    [Trait("AC", "AC-A5")]
    [InlineData(AnswerOutcome.Completed, true)]
    [InlineData(AnswerOutcome.Error, false)]
    public async Task Answer_MissingCitationsOrError_ShowsMatchingFeedback(AnswerOutcome outcome, bool warning)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var fake = new FakeAnswers { Result = Final(outcome) with { Text = warning ? "Bay A." : "" } };
        using var host = CreateHost(data, source, new FakeSearch(), configure: services => services.AddSingleton<IAnswerService>(fake));
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            vm.QueryText = "Where is the sensor?";
            vm.SubmitQuery();
            await vm.FinishPendingWorkAsync();
            var view = ResultsView(window);
            Assert.Equal(warning, Find<TextBlock>(view, "AnswerWarning").IsVisible);
            Assert.Equal(!warning, Find<TextBlock>(view, "AnswerState").IsVisible);
        });
    }

    private static AnswerResult Final(AnswerOutcome outcome) =>
        new("", [], outcome, ModelStatus.Ready, AnswerBackend.Cpu, new(default, default, default, null));

    private sealed class FakeAnswers : IAnswerService
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public ModelStatus Model { get; init; } = ModelStatus.Ready;
        public bool RanOnUiThread { get; private set; }
        public AnswerResult Result { get; init; } = Final(AnswerOutcome.NoAnswer);
        public AnswerLength? Length { get; private set; }
        public SearchSensitivity? Sensitivity { get; private set; }
        public int Unloads { get; private set; }
        public int Resets { get; private set; }
        public TaskCompletionSource? Release { get; init; }
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AnswerModelInfo> GetModelInfoAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new AnswerModelInfo(Model, 2));

        public void ResetModelLoadFailure() => Resets++;

        public Task UnloadAsync(CancellationToken cancellationToken)
        {
            Unloads++;
            return Task.CompletedTask;
        }

        public IAsyncEnumerable<AnswerUpdate> AskAsync(Guid documentId, string question, CancellationToken cancellationToken) =>
            AskAsync(documentId, question, SearchSensitivity.Medium, cancellationToken);

        public IAsyncEnumerable<AnswerUpdate> AskAsync(Guid documentId, string question, SearchSensitivity sensitivity,
            AnswerLength length, CancellationToken cancellationToken)
        {
            Length = length;
            return AskAsync(documentId, question, sensitivity, cancellationToken);
        }

        public async IAsyncEnumerable<AnswerUpdate> AskAsync(Guid documentId, string question, SearchSensitivity sensitivity,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Sensitivity = sensitivity;
            RanOnUiThread = Dispatcher.UIThread.CheckAccess();
            Interlocked.Increment(ref _calls);
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            if (Release is { } release)
            {
                yield return new(Text: "Bay A");
                await release.Task.WaitAsync(cancellationToken);
            }
            yield return new(Result: Result);
        }
    }
}
