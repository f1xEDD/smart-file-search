using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Answers;
using SmartFileSearch.Application.Answers;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Answers;
using Xunit;

namespace SmartFileSearch.IntegrationTests.ApplicationServices;

public sealed class AnswerServiceTests
{
    [Fact]
    [Trait("AC", "AC-A5")]
    public async Task AskAsync_FragmentedThinkingTags_DoNotStreamOrValidateThinking()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture(new FakeGenerator(["<th", "ink>hidden reasoning [99]", "</thi", "nk>Bay A [1]."]));
        var updates = await ReadAsync(fixture, await IndexAsync(fixture, token), "Where is the calibration sensor?", token);

        Assert.Equal("Bay A [1].", string.Concat(updates.Select(update => update.Text)));
        var final = updates[^1].Result!;
        Assert.Equal("Bay A [1].", final.Text);
        Assert.Equal(0, final.InvalidCitationCount);
        Assert.Single(final.Citations);
    }

    [Theory]
    [Trait("AC", "AC-A5")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AskAsync_InvalidCitations_StreamsOnlyValidNumbersAndMarksUnsupported(bool includeValid)
    {
        var token = TestContext.Current.CancellationToken;
        var generator = new FakeGenerator(includeValid ? ["The sensor is in bay A [", "1][56]", "."] : ["Bay A [56]."]);
        using var fixture = CreateFixture(generator);
        Guid documentId = await IndexAsync(fixture, token);
        var updates = await ReadAsync(fixture, documentId, "Where is the calibration sensor?", token);

        Assert.True(updates.Count > 1);
        Assert.DoesNotContain("56", string.Concat(updates.Select(update => update.Text)), StringComparison.Ordinal);
        var result = Assert.IsType<AnswerResult>(updates[^1].Result);
        Assert.Equal(AnswerOutcome.Completed, result.Outcome);
        Assert.Equal(!includeValid, result.Unverified);
        Assert.Equal(1, result.InvalidCitationCount);
        Assert.Contains("sensor is in bay A", generator.Prompt!.User, StringComparison.Ordinal);
        if (includeValid)
        {
            Assert.Equal(0, Assert.Single(Assert.Single(result.Citations).FragmentIds));
            Assert.Contains("[1]", result.Text, StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(result.Citations);
        }
    }

    [Fact]
    [Trait("AC", "AC-A2")]
    public async Task AskAsync_NoSearchResults_SkipsGeneration()
    {
        var token = TestContext.Current.CancellationToken;
        var generator = new FakeGenerator(["unexpected"]);
        using var fixture = CreateFixture(generator);
        Guid documentId = await IndexAsync(fixture, token);
        var updates = await ReadAsync(fixture, documentId, "Xyzzqtr 9876543210?", token);

        Assert.True(Assert.Single(updates).Result!.NoAnswer);
        Assert.Equal(0, generator.Requests);
    }

    [Fact]
    [Trait("AC", "AC-A2")]
    public async Task AskAsync_MarkerSplitAcrossChunks_ShowsNoAnswerWithNoStreamedMarker()
    {
        var token = TestContext.Current.CancellationToken;
        var generator = new FakeGenerator(["  ", "NO_", "ANSWER."]);
        using var fixture = CreateFixture(generator);
        var updates = await ReadAsync(fixture, await IndexAsync(fixture, token), "Where is the calibration sensor?", token);

        var final = Assert.Single(updates).Result!;
        Assert.True(final.NoAnswer);
        Assert.Empty(final.Text);
        Assert.Empty(final.Citations);
        Assert.Equal(1, Assert.Single(final.SearchedSources).Number);
        Assert.Equal(1, generator.Requests);
    }

    [Theory]
    [InlineData("The excerpt is ambiguous. NO_ANSWER [99]", true, "", 1)]
    [InlineData("NO_ANSWER The calibration sensor is in bay A [1].", false, "The calibration sensor is in bay A [1].", 0)]
    [InlineData("The calibration sensor is in bay A [1]. NO_ANSWER", false, "The calibration sensor is in bay A [1].", 0)]
    public async Task AskAsync_MarkerAnywhere_UsesValidatedCitationsToDecideOutcome(string response, bool noAnswer,
        string expected, int invalid)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture(new FakeGenerator([response]));
        var updates = await ReadAsync(fixture, await IndexAsync(fixture, token), "Where is the calibration sensor?", token);

        var final = updates[^1].Result!;
        Assert.Equal(noAnswer, final.NoAnswer);
        Assert.Equal(expected, final.Text);
        Assert.Equal(invalid, final.InvalidCitationCount);
        Assert.Equal(noAnswer ? 1 : 0, final.SearchedSources.Length);
        Assert.Equal(noAnswer ? 0 : 1, final.Citations.Length);
        Assert.DoesNotContain("NO_ANSWER", string.Concat(updates.Select(update => update.Text)), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "AC-A4")]
    public async Task AskAsync_CancelledAfterFirstChunk_PropagatesCancellation()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var generator = new FakeGenerator(["Started"], pause: true);
        using var fixture = CreateFixture(generator);
        Guid documentId = await IndexAsync(fixture, token);
        var service = fixture.Services.GetRequiredService<IAnswerService>();
        await using var updates = service.AskAsync(documentId, "Where is the calibration sensor?", cancellation.Token)
            .GetAsyncEnumerator(cancellation.Token);

        Assert.True(await updates.MoveNextAsync());
        Assert.Equal("Started", updates.Current.Text);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => updates.MoveNextAsync().AsTask());
    }

    [Fact]
    [Trait("AC", "AC-A4")]
    public async Task AskAsync_NewQuestionWithoutMatches_CancelsPreviousServiceRequest()
    {
        var token = TestContext.Current.CancellationToken;
        var generator = new FakeGenerator(["Started"], pause: true);
        using var fixture = CreateFixture(generator);
        Guid documentId = await IndexAsync(fixture, token);
        var service = fixture.Services.GetRequiredService<IAnswerService>();
        await using var updates = service.AskAsync(documentId, "Where is the calibration sensor?", token)
            .GetAsyncEnumerator(token);
        Assert.True(await updates.MoveNextAsync());
        var next = updates.MoveNextAsync().AsTask();

        var second = await ReadAsync(fixture, documentId, "Xyzzqtr 9876543210?", token);

        Assert.True(Assert.Single(second).Result!.NoAnswer);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(TimeSpan.FromSeconds(1), token));
        Assert.Equal(1, generator.Requests);
    }

    [Fact]
    [Trait("AC", "AC-A3")]
    public async Task AskAsync_DisabledSettingPersists_DoesNotLoadModel()
    {
        var token = TestContext.Current.CancellationToken;
        var generator = new FakeGenerator(["unexpected"]);
        using var fixture = CreateFixture(generator);
        var settings = fixture.Services.GetRequiredService<ISettingsStore>();
        var defaults = await settings.LoadAsync(token);
        Assert.True(defaults.AnswersEnabled);
        await settings.SaveAsync(defaults with { AnswersEnabled = false, AnswerMaxThreads = 3 }, token);
        using var restarted = fixture.CreateRestartedProvider();
        var persisted = await restarted.GetRequiredService<ISettingsStore>().LoadAsync(token);
        Assert.False(persisted.AnswersEnabled);
        Assert.Equal(3, persisted.AnswerMaxThreads);
        var updates = await ReadAsync(fixture, await IndexAsync(fixture, token), "Where is the calibration sensor?", token);
        Assert.Equal(AnswerOutcome.Disabled, Assert.Single(updates).Result!.Outcome);
        Assert.Equal(0, generator.Requests);
    }

    [Fact]
    [Trait("AC", "AC-A5")]
    public async Task AskAsync_UnclosedThinkingAndSplitControlTokens_OnlyVisibleAnswerIsCited()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture(new FakeGenerator(["<|im_", "start|>Bay ", "<tool_", "call>A [1].",
            "<|im_end|>", "<th", "ink>hidden [99]"]));
        var updates = await ReadAsync(fixture, await IndexAsync(fixture, token), "Where is the calibration sensor?", token);
        var final = updates[^1].Result!;
        Assert.Equal("Bay A [1].", final.Text);
        Assert.Equal(final.Text, string.Concat(updates.Select(update => update.Text)));
        Assert.Equal(0, final.InvalidCitationCount);
        Assert.Equal(1, Assert.Single(final.Citations).Number);
    }

    [Theory]
    [InlineData(AnswerLength.Brief, 120, 400)]
    [InlineData(AnswerLength.Detailed, 300, 1000)]
    public async Task AskAsync_PersistedLength_EnforcesPromptAndStreamLimits(AnswerLength length, int words, int tokens)
    {
        var token = TestContext.Current.CancellationToken;
        var generator = new FakeGenerator([string.Join(' ', Enumerable.Repeat("word", 310))]);
        using var fixture = CreateFixture(generator);
        var settings = fixture.Services.GetRequiredService<ISettingsStore>();
        await File.WriteAllTextAsync(fixture.Paths.SettingsPath, """{"theme":"dark","future":42}""", token);
        var defaults = await settings.LoadAsync(token);
        Assert.Equal(AnswerLength.Detailed, defaults.AnswerLength);
        await settings.SaveAsync(defaults with { AnswerLength = length }, token);
        using var restarted = fixture.CreateRestartedProvider();
        Assert.Equal(length, (await restarted.GetRequiredService<ISettingsStore>().LoadAsync(token)).AnswerLength);
        using var saved = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(fixture.Paths.SettingsPath, token));
        Assert.Equal(42, saved.RootElement.GetProperty("future").GetInt32());
        var updates = await ReadAsync(fixture, await IndexAsync(fixture, token), "Where is the calibration sensor?", token);
        Assert.Equal(tokens, generator.Prompt!.MaxTokens);
        Assert.Contains(FormattableString.Invariant($"{words} words"), generator.Prompt.System, StringComparison.Ordinal);
        string expected = string.Join(' ', Enumerable.Repeat("word", words));
        Assert.Equal(expected, string.Concat(updates.Select(update => update.Text)));
        Assert.Equal(expected, updates[^1].Result!.Text);
    }

    private static ApplicationTestLibrary CreateFixture(FakeGenerator generator) =>
        new(services => services.AddSingleton<IAnswerGenerator>(generator));

    private static async Task<Guid> IndexAsync(ApplicationTestLibrary fixture, CancellationToken token)
    {
        string path = await fixture.WriteTextAsync("calibration.txt", "The calibration sensor is in bay A.", token);
        var result = await fixture.Indexing.IndexAsync(path, new(), null, token);
        return Assert.IsType<Core.Documents.DocumentRecord>(result.Document).DocumentId;
    }

    private static async Task<List<AnswerUpdate>> ReadAsync(ApplicationTestLibrary fixture, Guid documentId,
        string question, CancellationToken cancellationToken)
    {
        var result = new List<AnswerUpdate>();
        await foreach (var update in fixture.Services.GetRequiredService<IAnswerService>()
            .AskAsync(documentId, question, cancellationToken))
        {
            result.Add(update);
        }
        return result;
    }

    private sealed class FakeGenerator(string[] chunks, bool pause = false) : IAnswerGenerator
    {
        public int Requests { get; private set; }
        public AnswerPrompt? Prompt { get; private set; }

        public Task<AnswerModelInfo> GetModelInfoAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new AnswerModelInfo(ModelStatus.Ready, 2, AnswerBackend.Cpu));

        public async IAsyncEnumerable<string> GenerateAsync(AnswerPromptFactory createPrompt, int maxThreads,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests++;
            Prompt = createPrompt(text => text.Length);
            foreach (string chunk in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return chunk;
            }
            if (pause)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        }
    }
}
