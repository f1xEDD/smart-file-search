using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Answers;
using SmartFileSearch.Application.Answers;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Cli;
using SmartFileSearch.Core.Answers;
using SmartFileSearch.Core.Search;
using Xunit;

namespace SmartFileSearch.IntegrationTests.ApplicationServices;

public sealed class AnswerServiceTests
{
    [Theory]
    [Trait("AC", "AC-A5")]
    [InlineData(false, AnswerLength.Brief)]
    [InlineData(false, AnswerLength.Detailed)]
    [InlineData(true, AnswerLength.Brief)]
    [InlineData(true, AnswerLength.Detailed)]
    public async Task AskAsync_FragmentedInstruction_StreamsOnlyValidatedRemainder(bool ru, AnswerLength length)
    {
        var token = TestContext.Current.CancellationToken;
        string instruction = ru
            ? "1. Есть прямой ответ для указанного объекта и условий — дай его со ссылкой [n] после каждого утверждения."
            : "The excerpts explicitly answer the question for the specified object and conditions: answer directly, citing each claim with [n].";
        string body = ru ? "Отсек A [1]." : "Bay A [1].";
        string response = "ANSWER\n" + instruction + " [98]\r\n" + body;
        var generator = new FakeGenerator(response.Select(c => c.ToString()).ToArray());
        using var fixture = CreateFixture(generator);
        Guid id = await IndexAsync(fixture, ru ? "Датчик калибровки находится в отсеке A." : "The calibration sensor is in bay A.", token);
        var service = fixture.Services.GetRequiredService<IAnswerService>();
        string question = ru ? "Где находится датчик калибровки?" : "Where is the calibration sensor?";
        var updates = new List<AnswerUpdate>();
        await foreach (var update in service.AskAsync(id, question, SearchSensitivity.Medium, length, token))
        {
            updates.Add(update);
        }

        Assert.StartsWith(ru ? "Ответь по-русски" : "Answer in English", generator.Prompt!.System, StringComparison.Ordinal);
        Assert.Equal(length == AnswerLength.Brief ? 400 : 1000, generator.Prompt.MaxTokens);
        Assert.True(updates.Count > 2);
        Assert.Equal(body, string.Concat(updates.Select(update => update.Text)));
        var final = Assert.IsType<AnswerResult>(updates[^1].Result);
        Assert.Equal(AnswerOutcome.Completed, final.Outcome);
        Assert.Equal(body, final.Text);
        Assert.Equal(1, Assert.Single(final.Citations).Number);
        Assert.Equal(0, final.InvalidCitationCount);
    }

    [Theory]
    [Trait("AC", "AC-A4")]
    [Trait("AC", "AC-A5")]
    [InlineData("Bay A.", AnswerOutcome.Completed, true)]
    [InlineData("Отсек A [1].", AnswerOutcome.Completed, false)]
    [InlineData("No information in the document.\nThe sensor is in bay A [1].", AnswerOutcome.Partial, false)]
    [InlineData("В документе срок не указан.\nДатчик находится в первом отсеке [1].", AnswerOutcome.Partial, false)]
    [InlineData("It is not mentioned in the excerpts.\n[99]", AnswerOutcome.NoAnswer, false)]
    [InlineData("В документе нет информации.\n", AnswerOutcome.NoAnswer, false)]
    [InlineData("В документах отсутствует информация.\n[1] [1]", AnswerOutcome.NoAnswer, false)]
    [InlineData("The manual lacks details.\nOnly four words here [1].", AnswerOutcome.NoAnswer, false)]
    [InlineData("В документе порядок не предусмотрен.\nДатчик находится в первом отсеке [1].", AnswerOutcome.Partial, false)]
    [InlineData("It is absent from the document.\nThe sensor is in bay A [1].", AnswerOutcome.Partial, false)]
    public async Task AskAsync_FragmentedAnswerMarker_ClassifiesOnlyVisibleBody(string body, AnswerOutcome outcome,
        bool unverified)
    {
        var token = TestContext.Current.CancellationToken;
        string raw = "  aNsWeR \r\n" + body;
        using var fixture = CreateFixture(new FakeGenerator(raw.Select(c => c.ToString()).ToArray()));
        var updates = await ReadAsync(fixture, await IndexAsync(fixture, token), "Where is the calibration sensor?", token);
        var final = updates[^1].Result!;
        Assert.Equal(outcome, final.Outcome);
        Assert.Equal(unverified, final.Unverified);
        Assert.Equal(outcome == AnswerOutcome.NoAnswer ? "" : body, final.Text);
        Assert.Equal(final.Text, string.Concat(updates.Select(update => update.Text)));
        if (outcome == AnswerOutcome.NoAnswer)
        {
            Assert.Single(updates);
        }
    }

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
    [Trait("AC", "AC-A2")]
    [InlineData("The excerpt is ambiguous. NO_ANSWER [99]", true, "", 1)]
    [InlineData("No evidence. NO_ANSWER [1]", true, "", 0)]
    [InlineData("No evidence. NO_ANSWER", true, "", 0)]
    [InlineData("NO_ANSWER The calibration sensor is in bay A [1].", false, "The calibration sensor is in bay A [1].", 0)]
    [InlineData("The calibration sensor is in bay A [1]. NO_ANSWER", false, "The calibration sensor is in bay A [1].", 0)]
    [InlineData("Missing. The sensor is in bay A [1]. NO_ANSWER", false, "Missing. The sensor is in bay A [1].", 0)]
    public async Task AskAsync_MarkerAnywhere_UsesValidatedCitationsToDecideOutcome(string response, bool noAnswer,
        string expected, int invalid)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture(new FakeGenerator([response]));
        var updates = await ReadAsync(fixture, await IndexAsync(fixture, token), "Where is the calibration sensor?", token);

        var final = updates[^1].Result!;
        Assert.Equal(noAnswer, final.NoAnswer);
        Assert.Equal(noAnswer ? AnswerOutcome.NoAnswer : AnswerOutcome.Partial, final.Outcome);
        Assert.Equal(expected, final.Text);
        Assert.Equal(invalid, final.InvalidCitationCount);
        Assert.Equal(noAnswer ? 1 : 0, final.SearchedSources.Length);
        Assert.Equal(noAnswer ? 0 : 1, final.Citations.Length);
        Assert.DoesNotContain("NO_ANSWER", string.Concat(updates.Select(update => update.Text)), StringComparison.Ordinal);
    }

    [Theory]
    [Trait("AC", "AC-A2")]
    [InlineData("  PaRtIaL_AnSwEr \r\n")]
    [InlineData("\tpartial  _  answer \n")]
    [InlineData("<think>NO_ANSWER [99]</think>PARTIAL_ANSWER\n")]
    public async Task AskAsync_FragmentedPartialMarker_StreamsOnlyCitedBody(string marker)
    {
        var token = TestContext.Current.CancellationToken;
        const string body = "No diagram.\nThe sensor is in bay A [1].";
        using var fixture = CreateFixture(new FakeGenerator((marker + body).Select(c => c.ToString()).ToArray()));
        var updates = await ReadAsync(fixture, await IndexAsync(fixture, token), "Where is the calibration sensor?", token);

        Assert.True(updates.Count > 2);
        Assert.Equal(body, string.Concat(updates.Select(update => update.Text)));
        Assert.True(updates[0].HasValidCitation);
        var final = updates[^1].Result!;
        Assert.Equal(AnswerOutcome.Partial, final.Outcome);
        Assert.False(final.Unverified);
        Assert.Equal(body, final.Text);
        Assert.Equal(1, Assert.Single(final.Citations).Number);
        Assert.Equal(0, final.InvalidCitationCount);
        Assert.Empty(final.SearchedSources);
    }

    [Theory]
    [Trait("AC", "AC-A4")]
    [InlineData("PARTIAL_ANSWER\nНет данных.\nДатчик находится в первом отсеке [1].")]
    [InlineData("ANSWER\nThe diagram is absent from the document.\nThe sensor is in bay A [1].")]
    public async Task AskAsync_FragmentedCitationTail_OmitsDetachedLabels(string response)
    {
        var token = TestContext.Current.CancellationToken;
        string raw = response + "\r\n[1] [1] [99]";
        using var fixture = CreateFixture(new FakeGenerator(raw.Select(c => c.ToString()).ToArray()));
        var updates = await ReadAsync(fixture, await IndexAsync(fixture, token), "Where is the calibration sensor?", token);
        var final = updates[^1].Result!;
        Assert.Equal(AnswerOutcome.Partial, final.Outcome);
        Assert.Equal(response[(response.IndexOf('\n') + 1)..], final.Text);
        Assert.Equal(final.Text, string.Concat(updates.Select(update => update.Text)));
        Assert.Equal(1, final.InvalidCitationCount);
    }

    [Theory]
    [Trait("AC", "AC-A2")]
    [InlineData("", 0)]
    [InlineData("[99]", 1)]
    [InlineData("<think>[1]</think>", 0)]
    public async Task AskAsync_UncitedPartial_RefusesWithoutStreaming(string citation, int invalid)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture(new FakeGenerator(["PAR", "TIAL_", "ANSWER\n", "Missing. ", citation]));
        var updates = await ReadAsync(fixture, await IndexAsync(fixture, token), "Where is the calibration sensor?", token);

        var final = Assert.Single(updates).Result!;
        Assert.True(final.NoAnswer);
        Assert.False(final.Unverified);
        Assert.Empty(final.Text);
        Assert.Empty(final.Citations);
        Assert.Single(final.SearchedSources);
        Assert.Equal(invalid, final.InvalidCitationCount);
    }

    [Theory]
    [Trait("AC", "AC-A1")]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task WriteAnswerAsync_TrailingRefusal_EmitsOnlyFinalStatusAndSupportedText(bool cited, bool json)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture(new FakeGenerator(["Missing. The sensor is in bay A", cited ? " [1]." : ".", " NO_", "ANSWER"]));
        var service = fixture.Services.GetRequiredService<IAnswerService>();
        var updates = service.AskAsync(await IndexAsync(fixture, token), "Where is the calibration sensor?", token);
        using var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        using var error = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(0, await SfsCli.WriteAnswerAsync(updates, json, output, error, token));
        Assert.Empty(error.ToString());
        string value = output.ToString();
        if (json)
        {
            using var parsed = JsonDocument.Parse(value);
            var root = parsed.RootElement;
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Partial", root.GetProperty("outcome").GetString());
            Assert.True(root.GetProperty("partial").GetBoolean());
            Assert.Equal("Missing. The sensor is in bay A [1].", root.GetProperty("text").GetString());
            Assert.Equal(1, root.GetProperty("citations")[0].GetProperty("number").GetInt32());
        }
        else
        {
            bool ru = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
            string label = ru ? "Точного ответа нет — ближайшее в документе" : "No exact answer — closest in the document";
            string refusal = ru ? "В документе ответа не найдено" : "No answer found in the document";
            Assert.Equal(cited ? $"Missing. The sensor is in bay A [1].{Environment.NewLine}{label}" : refusal, value.Trim());
        }
    }

    [Theory]
    [Trait("AC", "AC-A3")]
    [InlineData("First step [1].", " Then proceed. [1]")]
    [InlineData("Выполните проверку.", " Затем отключите питание [1].")]
    public async Task AskAsync_SingleLine_StreamsAfterFirstSentence(string first, string rest)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture(new FakeGenerator(("ANSWER\n" + first + rest).Select(c => c.ToString()).ToArray()));
        var updates = await ReadAsync(fixture, await IndexAsync(fixture, token), "Where is the calibration sensor?", token);
        Assert.Equal(first, updates[0].Text);
        Assert.True(updates.Count > 3);
        Assert.Equal(first + rest, string.Concat(updates.Select(update => update.Text)));
        Assert.Equal(first + rest, updates[^1].Result!.Text);
    }

    [Fact]
    [Trait("AC", "AC-A4")]
    public async Task WriteAnswerAsync_CitedDraftThenRefusal_DiscardsDraft()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture(new FakeGenerator(["Draft [1].", " NO_ANSWER"]));
        var service = fixture.Services.GetRequiredService<IAnswerService>();
        var updates = service.AskAsync(await IndexAsync(fixture, token), "Where is the calibration sensor?", token);
        using var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(0, await SfsCli.WriteAnswerAsync(updates, false, output, TextWriter.Null, token));
        Assert.DoesNotContain("Draft", output.ToString(), StringComparison.Ordinal);
        Assert.Single(output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    [Trait("AC", "AC-A4")]
    public async Task AskAsync_CancelledAfterFirstChunk_PropagatesCancellation()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var generator = new FakeGenerator(["Started\n"], pause: true);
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
        var generator = new FakeGenerator(["Started\n"], pause: true);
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

    private static Task<Guid> IndexAsync(ApplicationTestLibrary fixture, CancellationToken token) =>
        IndexAsync(fixture, "The calibration sensor is in bay A.", token);

    private static async Task<Guid> IndexAsync(ApplicationTestLibrary fixture, string text, CancellationToken token)
    {
        string path = await fixture.WriteTextAsync("calibration.txt", text, token);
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
