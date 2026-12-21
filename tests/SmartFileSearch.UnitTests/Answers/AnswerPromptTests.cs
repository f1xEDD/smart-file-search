using System.Collections.Immutable;
using SmartFileSearch.Application.Answers;
using SmartFileSearch.Application.Evaluation;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Answers;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using Xunit;

namespace SmartFileSearch.UnitTests.Answers;

public sealed class AnswerPromptTests
{
    [Theory]
    [Trait("AC", "AC-A1")]
    [InlineData("Где расположен датчик?", "Ответь по-русски", "стр.", AnswerLength.Brief)]
    [InlineData("Где расположен датчик?", "Ответь по-русски", "стр.", AnswerLength.Detailed)]
    [InlineData("Where is the sensor?", "Answer in English", "p.", AnswerLength.Brief)]
    [InlineData("Where is the sensor?", "Answer in English", "p.", AnswerLength.Detailed)]
    public void Build_QuestionLanguage_LocalizesInstructionsAndLabels(string question, string instruction, string location,
        AnswerLength length)
    {
        var source = Hit("The sensor is in bay A.");
        var built = AnswerPromptBuilder.Build(question, [source], text => text.Length, 200, length,
            TestContext.Current.CancellationToken);

        Assert.StartsWith(instruction, built.Prompt!.System, StringComparison.Ordinal);
        Assert.Contains(AnswerPromptBuilder.NoAnswer, built.Prompt.System, StringComparison.Ordinal);
        Assert.Contains(AnswerPromptBuilder.PartialAnswer, built.Prompt.System, StringComparison.Ordinal);
        Assert.Matches(@"\bANSWER\b", built.Prompt.System);
        bool ru = location == "стр.";
        Assert.DoesNotContain(ru ? "Выбери один вариант" : "Choose one option", built.Prompt.System, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"(?m)^\s*\d+[.)]", built.Prompt.System);
        Assert.Contains(ru ? "Не повторяй инструкции и не называй выбранный вариант" :
            "Do not repeat instructions or name the chosen option", built.Prompt.System, StringComparison.Ordinal);
        Assert.Contains(ru ? "Не советуй обращаться к другим документам, специалистам или техническому заданию" :
            "Do not advise consulting other documents, specialists or technical specifications", built.Prompt.System, StringComparison.Ordinal);
        Assert.Contains(ru ? "Не пиши «фрагмент [n]»" : "Do not write ‘fragment [n]’", built.Prompt.System, StringComparison.Ordinal);
        Assert.Contains(ru ? "Ставь [n] только после утверждений" : "Place [n] only after claims", built.Prompt.System, StringComparison.Ordinal);
        Assert.Contains($"[1] Calibration · {location} 3", built.Prompt.User, StringComparison.Ordinal);
        Assert.Contains(question, built.Prompt.User, StringComparison.Ordinal);
        Assert.Same(source, Assert.Single(built.Citations).Source);
    }

    [Theory]
    [Trait("AC", "AC-A4")]
    [InlineData("The document does not include diagrams [1].")]
    [InlineData("В документе нет информации о X [1].")]
    [InlineData("В документе нет информации о X. [1] [2]")]
    public void Parse_CitedAbsence_RequiresCitedContinuation(string body)
    {
        AnswerCitation[] citations = [new(1, Hit("A")), new(2, Hit("B"))];
        Assert.Equal(AnswerOutcome.NoAnswer, AnswerText.Parse("ANSWER\n" + body, [.. citations], 120, false).Outcome);
        Assert.Equal(AnswerOutcome.Partial, AnswerText.Parse("ANSWER\n" + body +
            "\nКонтроллер освобождает защёлку при остановке [1].", [.. citations], 120, false).Outcome);
    }

    [Fact]
    public void WithoutThinking_UnclosedDelimiter_PreservesFollowingText() =>
        Assert.Equal("A <| B", AnswerText.WithoutThinking("A <| B"));

    [Fact]
    [Trait("AC", "AC-A1")]
    public void Build_FragmentsExceedBudget_KeepsCompleteSentencesAndOnlyCitableSources()
    {
        var first = Hit("Keep this sentence. The next sentence is too long to fit within the remaining budget.");
        var second = Hit("This entire sentence is longer than the small amount of space that remains.");
        var built = AnswerPromptBuilder.Build("Where?", [first, second], text => text.Length, 57,
            TestContext.Current.CancellationToken);

        Assert.Contains("Keep this sentence.", built.Prompt!.User, StringComparison.Ordinal);
        Assert.DoesNotContain("The next", built.Prompt.User, StringComparison.Ordinal);
        Assert.DoesNotContain("[2]", built.Prompt.User, StringComparison.Ordinal);
        Assert.Same(first, Assert.Single(built.Citations).Source);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Build_HighlightNearEndOfLongFragment_KeepsHeadingAndEvidence(bool oneLongSentence)
    {
        const string evidence = "Open the calibration panel";
        string prefix = oneLongSentence
            ? string.Concat(Enumerable.Repeat("Unrelated notes ", 40))
            : string.Concat(Enumerable.Repeat("Unrelated notes. ", 40));
        string text = "Omit the opening. " + prefix + evidence + ". Finish the task.";
        int start = text.IndexOf(evidence, StringComparison.Ordinal);
        var source = Hit(text) with { Highlights = [new(start, start + evidence.Length)] };

        var built = AnswerPromptBuilder.Build("Where?", [source], value => value.Length, 90,
            TestContext.Current.CancellationToken);

        Assert.Contains("[1] Calibration · p. 3", built.Prompt!.User, StringComparison.Ordinal);
        Assert.Contains(evidence, built.Prompt.User, StringComparison.Ordinal);
        Assert.DoesNotContain("Omit the opening", built.Prompt.User, StringComparison.Ordinal);
        Assert.Same(source, Assert.Single(built.Citations).Source);
    }

    [Fact]
    public void Build_TenLongFragments_RetainsEvidenceFromEachWithinSixThousandTokens()
    {
        const string evidence = "Use the calibration panel.";
        string text = string.Concat(Enumerable.Repeat("Unrelated notes for the previous operation. ", 100)) + evidence;
        var source = Hit(text) with { Highlights = [new(text.Length - evidence.Length, text.Length)] };

        var built = AnswerPromptBuilder.Build("Where?", Enumerable.Repeat(source, 10).ToArray(),
            value => value.Length, AnswerPromptBuilder.FragmentBudget, TestContext.Current.CancellationToken);

        string excerpts = built.Prompt!.User["Excerpts\n".Length..built.Prompt.User.IndexOf("Question\n", StringComparison.Ordinal)];
        Assert.InRange(excerpts.Length, 1, 6000);
        Assert.Equal(Enumerable.Range(1, 10), built.Citations.Select(citation => citation.Number));
        Assert.Equal(10, excerpts.Split(evidence, StringSplitOptions.None).Length - 1);
    }

    [Theory]
    [InlineData(AnswerLength.Brief, "120 слов", 400)]
    [InlineData(AnswerLength.Detailed, "300 слов", 1000)]
    public void Build_MaximumQuestion_RetainsSourcesWithinWindow(AnswerLength length, string words, int maxTokens)
    {
        var source = Hit(new string('я', 1800));
        var built = AnswerPromptBuilder.Build(new string('а', 2200), Enumerable.Repeat(source, 10).ToArray(),
            text => text.Length, AnswerPromptBuilder.FragmentBudget, length, TestContext.Current.CancellationToken);
        Assert.Equal(10, built.Citations.Length);
        Assert.Equal(maxTokens, built.Prompt!.MaxTokens);
        Assert.Contains(words, built.Prompt.System, StringComparison.Ordinal);
        Assert.True(built.Prompt.User.Length + built.Prompt.System.Length + built.Prompt.MaxTokens < 8192);
    }

    [Fact]
    public void Build_OnlyHeadingMatched_RetainsHeadingAndExcerptFromLongSentence()
    {
        var source = Hit("Start with the sensor " + new string('x', 500));

        var built = AnswerPromptBuilder.Build("Where?", [source], value => value.Length, 75,
            TestContext.Current.CancellationToken);

        Assert.Contains("[1] Calibration · p. 3\nStart with the sensor", built.Prompt!.User, StringComparison.Ordinal);
        Assert.Same(source, Assert.Single(built.Citations).Source);
    }

    [Fact]
    [Trait("AC", "AC-A5")]
    public void Validate_MixedAndDuplicateNumbers_MapsValidCitationsOnceInOrder()
    {
        var first = new AnswerCitation(1, Hit("First"));
        var second = new AnswerCitation(2, Hit("Second"));
        var parsed = AnswerText.Validate("A [2]. B [99][1][2][-1][9999999999999999999999].", [first, second]);

        Assert.Equal("A [2]. B [1][2].", parsed.Text);
        Assert.Equal([second, first], parsed.Citations.AsEnumerable());
        Assert.Equal(3, parsed.Invalid);
        Assert.Equal("A\nB ", AnswerText.Parse("A\nB [9", [first, second], 120, streaming: true).Text);
        Assert.Equal("A\nB ", AnswerText.Parse("A\nB [99]", [first, second], 120, streaming: true).Text);
    }

    [Theory]
    [InlineData("[1, 7]", "[1]", 1)]
    [InlineData("[1,7]", "[1]", 1)]
    [InlineData("[2-3]", "[2][3]", 0)]
    [InlineData("[2–3]", "[2][3]", 0)]
    [InlineData("[0–2, 8]", "[1][2]", 2)]
    public void Validate_GroupedCitations_ExpandsNumbersAndCountsInvalidEntries(string input, string expected, int invalid)
    {
        var sources = Enumerable.Range(1, 3).Select(number => new AnswerCitation(number, Hit("Evidence")))
            .ToImmutableArray();

        var actual = AnswerText.Validate(input, sources);

        Assert.Equal(expected, actual.Text);
        Assert.Equal(invalid, actual.Invalid);
        Assert.All(actual.Citations, citation => Assert.Same(sources[citation.Number - 1], citation));
        Assert.Equal("A\nText ", AnswerText.Parse("A\nText [1, ", sources, 120, streaming: true).Text);
    }

    [Theory]
    [Trait("AC", "AC-A4")]
    [InlineData("В документе НЕТ ИНФОРМАЦИИ о датчике.")]
    [InlineData("Документ не содержит данных.")]
    [InlineData("В документе Процесс не описан.")]
    [InlineData("В документе Дата не указана.")]
    [InlineData("There is no information about the sensor in the excerpts.")]
    [InlineData("The document does not contain the date.")]
    [InlineData("The document does not mention a date in the excerpts.")]
    [InlineData("The document does not specify a date in the excerpts.")]
    [InlineData("The process is not described in the excerpts.")]
    [InlineData("The date is NOT SPECIFIED in the excerpts.")]
    [InlineData("The sensor is not mentioned in the excerpts.")]
    [InlineData("В документах отсутствует информация.")]
    [InlineData("В документе Порядок не приводится.")]
    [InlineData("В документе Режим не предусмотрен.")]
    [InlineData("В документе Замена не описана.")]
    [InlineData("В документе Действие не описано.")]
    [InlineData("В документе Шаги не описаны.")]
    [InlineData("В документе Нет сведений.")]
    [InlineData("В документе Нет данных.")]
    [InlineData("The action is not provided in the excerpts.")]
    [InlineData("The action is absent in the excerpts.")]
    [InlineData("The manual lacks details.")]
    [InlineData("There is no description in the excerpts.")]
    public void Parse_AbsenceInFirstSentence_RequiresValidEvidence(string sentence)
    {
        var source = new AnswerCitation(1, Hit("Evidence"));
        foreach (string prefix in new[] { "", "ANSWER\n", "pArTiAl_AnSwEr\r\n" })
        {
            foreach (bool streaming in new[] { true, false })
            {
                string raw = prefix + sentence + "\n";
                var refusal = AnswerText.Parse(raw + "[99]", [source], 120, streaming);
                Assert.Equal(AnswerOutcome.NoAnswer, refusal.Outcome);
                Assert.Empty(refusal.Text);
                Assert.Equal(1, refusal.Invalid);
                var partial = AnswerText.Parse(raw + "The sensor sits inside housing [1].", [source], 120, streaming);
                Assert.Equal(AnswerOutcome.Partial, partial.Outcome);
                Assert.Same(source, Assert.Single(partial.Citations));
                Assert.Equal(sentence + "\nThe sensor sits inside housing [1].", partial.Text);
            }
        }
    }

    [Theory]
    [Trait("AC", "AC-A4")]
    [InlineData("Only four words here [1][1].")]
    [InlineData("One two [1]. Three four five.")]
    [InlineData("One two three four five [99].")]
    [InlineData("One two three four five.\n[1] [1]")]
    [InlineData("[1] [1]")]
    public void Parse_NoSubstantiveCitedSentence_Refuses(string tail)
    {
        foreach (string marker in new[] { "ANSWER", "PARTIAL_ANSWER" })
        {
            string raw = marker + "\nThe requested action is absent from the document.\n" + tail;
            var result = AnswerText.Parse(raw, [new(1, Hit("Evidence"))], 120, streaming: false);
            Assert.Equal(AnswerOutcome.NoAnswer, result.Outcome);
            Assert.Empty(result.Citations);
            Assert.Empty(result.Text);
        }
    }

    [Fact]
    [Trait("AC", "AC-A4")]
    public void Parse_DetachedLabels_KeepsOnlyCitedFactAndItsSource()
    {
        const string raw = "PARTIAL_ANSWER\nMissing.\n[2]\nOne two three four five [1]. [2] [99]";
        var result = AnswerText.Parse(raw, [new(1, Hit("A")), new(2, Hit("B"))], 120, streaming: false);
        Assert.Equal(AnswerOutcome.Partial, result.Outcome);
        Assert.Equal("Missing.\nOne two three four five [1].", result.Text);
        Assert.Equal(1, Assert.Single(result.Citations).Number);
        Assert.Equal(1, result.Invalid);
    }

    [Theory]
    [Trait("AC", "AC-A5")]
    [InlineData("Сделай X. [1]\nСделай Y. [2]")]
    [InlineData("X [1]. Y. [2]")]
    [InlineData("X [1]. [2]")]
    [InlineData("X. [1] [2]")]
    public void Parse_PostSentenceCitations_PreservesBothSources(string body)
    {
        var result = AnswerText.Parse("ANSWER\n" + body, [new(1, Hit("A")), new(2, Hit("B"))], 120, false);
        Assert.Equal(AnswerOutcome.Completed, result.Outcome);
        Assert.Equal(body, result.Text);
        Assert.Equal([1, 2], result.Citations.Select(c => c.Number));
        Assert.Equal(0, result.Invalid);
    }

    [Theory]
    [Trait("AC", "AC-A4")]
    [InlineData("Ремонт шланга не предусмотрен [1].")]
    [InlineData("Если напряжение отсутствует, замените предохранитель [2].")]
    [InlineData("Lack of lubrication causes overheating [1].")]
    [InlineData("The kit does not include gaskets [1].")]
    [InlineData("No information is stored on the device [1].")]
    [InlineData("The manual reports lack of lubrication.")]
    [InlineData("Ремонт шланга не предусмотрен.")]
    [InlineData("The kit does not include gaskets.")]
    [InlineData("Manual operation is not described [1].")]
    [InlineData("Inspect the seals for the specified object and conditions [1].")]
    public void Parse_NegativeFactOrSharedPhrase_PreservesDirectAnswer(string body)
    {
        var result = AnswerText.Parse("ANSWER\n" + body, [new(1, Hit("A")), new(2, Hit("B"))], 120, false);
        Assert.Equal(AnswerOutcome.Completed, result.Outcome);
        Assert.Equal(body, result.Text);
    }

    [Theory]
    [Trait("AC", "AC-A4")]
    [InlineData("One two three four five. [1]")]
    [InlineData("Контроллер освобождает защёлку при остановке [1].")]
    [InlineData("1. Set the pressure to 2.5 bar [1].")]
    public void Parse_SingleCitedFact_AcceptsPartial(string body)
    {
        Assert.Single(AnswerText.Sentences(body));
        var result = AnswerText.Parse("PARTIAL_ANSWER\n" + body, [new(1, Hit("A"))], 120, false);
        Assert.Equal(AnswerOutcome.Partial, result.Outcome);
        Assert.Equal(body, result.Text);
    }

    [Fact]
    [Trait("AC", "AC-A4")]
    public void Parse_AbsenceWithSeparateLabels_Refuses()
    {
        var sources = Enumerable.Range(1, 6).Select(i => new AnswerCitation(i, Hit("A"))).ToImmutableArray();
        Assert.Equal(AnswerOutcome.NoAnswer, AnswerText.Parse(
            "ANSWER\nВ документе нет информации о ремонте.\n[4] [6]", sources, 120, false).Outcome);
        Assert.Equal(AnswerOutcome.NoAnswer, AnswerText.Parse(
            "PARTIAL_ANSWER\nВ предоставленных документах отсутствует информация о ремонте [1].", sources, 120, false).Outcome);
    }

    [Theory]
    [Trait("AC", "AC-A5")]
    [InlineData("Answer the call [1]. The time is not specified.")]
    [InlineData("Датчик в отсеке [1]. Цвет не указан.")]
    public void Parse_AbsenceOnlyInLaterSentence_PreservesDirectAnswer(string body)
    {
        var result = AnswerText.Parse("ANSWER\n" + body, [new(1, Hit("Evidence"))], 120, streaming: false);
        Assert.Equal(AnswerOutcome.Completed, result.Outcome);
        Assert.Equal(body, result.Text);
    }

    [Theory]
    [Trait("AC", "AC-A5")]
    [InlineData("The EXCERPTS explicitly answer...")]
    [InlineData("Есть прямой ОТВЕТ!")]
    [InlineData("Intro: for the specified object, and conditions — details.")]
    [InlineData("Вводная: для указанного объекта и условий — дай пояснение.")]
    [InlineData("Do not repeat instructions or name the chosen option.")]
    [InlineData("Не повторяй инструкции и не называй выбранный вариант.")]
    public void Parse_InstructionFirstLine_ValidatesOnlyRemainingCitations(string instruction)
    {
        var first = new AnswerCitation(1, Hit("First"));
        var second = new AnswerCitation(2, Hit("Second"));
        string line = $"<think>hidden</think> {instruction} [98]";
        Assert.Empty(AnswerText.Parse(line, [first, second], 120, streaming: true).Text);
        Assert.Equal(AnswerOutcome.NoAnswer, AnswerText.Parse(line, [first, second], 120, streaming: false).Outcome);
        foreach (bool streaming in new[] { true, false })
        {
            var result = AnswerText.Parse(line + "\r\nFact [2][99].", [first, second], 120, streaming);
            Assert.Equal(AnswerOutcome.Completed, result.Outcome);
            Assert.Equal("Fact [2].", result.Text);
            Assert.Same(second, Assert.Single(result.Citations));
            Assert.Equal(1, result.Invalid);
        }
    }

    [Fact]
    [Trait("AC", "AC-A5")]
    public void Parse_PartialWithEvidenceOnlyInInstruction_Refuses()
    {
        const string raw = "PARTIAL_ANSWER\nAnswer directly for the specified object and conditions [1].\nMissing.";
        foreach (bool streaming in new[] { true, false })
        {
            var result = AnswerText.Parse(raw, [new(1, Hit("Evidence"))], 120, streaming);
            Assert.Equal(AnswerOutcome.NoAnswer, result.Outcome);
            Assert.Empty(result.Citations);
            Assert.Empty(result.Text);
        }
    }

    [Fact]
    [Trait("AC", "AC-A5")]
    public void Parse_FiveSharedWordsInOrdinaryLine_PreservesAnswer()
    {
        const string raw = "Check the specified object and conditions [1].\nThen stop.";
        foreach (bool streaming in new[] { true, false })
        {
            var result = AnswerText.Parse(raw, [new(1, Hit("Evidence"))], 120, streaming);
            Assert.Equal(raw, result.Text);
            Assert.Single(result.Citations);
        }
    }

    [Theory]
    [Trait("AC", "AC-A5")]
    [InlineData(120)]
    [InlineData(300)]
    public void Parse_PartialWordLimit_RequiresEvidenceWithinVisibleWords(int limit)
    {
        var source = new AnswerCitation(1, Hit("Evidence"));
        string prefix = "PARTIAL_ANSWER\nword\n" + string.Concat(Enumerable.Repeat("word ", limit - 2));
        foreach (bool streaming in new[] { true, false })
        {
            var supported = AnswerText.Parse(prefix + "[1] overflow", [source], limit, streaming);
            Assert.Equal(AnswerOutcome.Partial, supported.Outcome);
            Assert.Equal(limit, supported.Text.Split([' ', '\n']).Length);
            Assert.EndsWith("[1]", supported.Text, StringComparison.Ordinal);
            var unsupported = AnswerText.Parse(prefix + "word [1]", [source], limit, streaming);
            Assert.Equal(AnswerOutcome.NoAnswer, unsupported.Outcome);
            Assert.Empty(unsupported.Text);
            Assert.Empty(unsupported.Citations);
        }
    }

    [Theory]
    [InlineData(AnswerOutcome.NoAnswer, false, true)]
    [InlineData(AnswerOutcome.Partial, true, true)]
    [InlineData(AnswerOutcome.Partial, false, false)]
    [InlineData(AnswerOutcome.Completed, true, false)]
    [InlineData(AnswerOutcome.Completed, false, false)]
    public void MeasureCase_OptionalRefusal_ScoresSeparately(AnswerOutcome outcome, bool cited, bool passed)
    {
        var item = new AnswerEvaluationCase("other", "doc", "?", ["evidence"], AnswerOutcome.Partial, AllowRefusal: true);
        var measurement = AnswerEvaluation.MeasureCase(item, new("", cited ? [new(1, Hit("evidence"))] : [],
            outcome, ModelStatus.Ready, AnswerBackend.Cpu, new(default, default, default, null)));
        Assert.Equal(passed, measurement.PartialOrRefusalPassed);
        Assert.Equal(cited ? 1 : 0, measurement.ValidCitations);
        Assert.Equal(!cited && outcome == AnswerOutcome.Completed, measurement.Unverified);
        var summary = AnswerEvaluation.Summarize(AnswerBackend.Cpu, [measurement], 0, 0);
        Assert.Equal(0, summary.ExpectedAnswers);
        Assert.Equal(0, summary.ExpectedPartials);
        Assert.Equal(0, summary.ExpectedNoAnswers);
    }

    [Fact]
    [Trait("AC", "AC-A6")]
    public void Summarize_MixedExpectations_ScoresEvidenceAndFalsePartialsSeparately()
    {
        var exact = new AnswerEvaluationCase("a", "doc", "?", ["evidence"]);
        var partial = exact with { Expected = AnswerOutcome.Partial };
        var offTopic = exact with { Support = [] };
        static AnswerResult Answer(AnswerOutcome outcome, string source = "evidence") =>
            new("", outcome == AnswerOutcome.NoAnswer ? [] : [new(1, Hit(source))], outcome, ModelStatus.Ready,
                AnswerBackend.Cpu, new(default, default, default, null));

        var summary = AnswerEvaluation.Summarize(AnswerBackend.Cpu,
        [
            AnswerEvaluation.MeasureCase(exact, Answer(AnswerOutcome.Completed)),
            AnswerEvaluation.MeasureCase(partial, Answer(AnswerOutcome.Completed)),
            AnswerEvaluation.MeasureCase(partial, Answer(AnswerOutcome.Partial)),
            AnswerEvaluation.MeasureCase(partial, Answer(AnswerOutcome.Partial, "unrelated")),
            AnswerEvaluation.MeasureCase(offTopic, Answer(AnswerOutcome.Partial)),
            AnswerEvaluation.MeasureCase(offTopic, Answer(AnswerOutcome.NoAnswer)),
            AnswerEvaluation.MeasureCase(offTopic, Answer(AnswerOutcome.Completed) with { InvalidCitationCount = 1 })
        ], 0, 0);

        Assert.Equal(1, summary.ExpectedAnswers);
        Assert.Equal(1, summary.SupportedRate);
        Assert.Equal(3, summary.ExpectedPartials);
        Assert.Equal(2d / 3, summary.PartialRate);
        Assert.Equal(3, summary.ExpectedNoAnswers);
        Assert.Equal(1d / 3, summary.CorrectNoAnswerRate);
        Assert.Equal(1, summary.FalsePartials);
        Assert.Equal(1d / 3, summary.FalsePartialRate);
        Assert.Equal(1d / 7, summary.InvalidCitationRate);
    }

    private static SearchResult Hit(string text) => new([4], text, new(0, text.Length), [],
        new(0, text.Length, 3, 3), new(["Calibration"]), 1, RelevanceTier.High,
        new([], 0, 0, 0, 0, 0, 0, false, 0));
}
