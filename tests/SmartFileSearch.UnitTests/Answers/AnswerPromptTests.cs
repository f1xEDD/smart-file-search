using System.Collections.Immutable;
using SmartFileSearch.Application.Answers;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using Xunit;

namespace SmartFileSearch.UnitTests.Answers;

public sealed class AnswerPromptTests
{
    [Theory]
    [Trait("AC", "AC-A1")]
    [InlineData("Где расположен датчик?", "Ответь по-русски", "стр.")]
    [InlineData("Where is the sensor?", "Answer in English", "p.")]
    public void Build_QuestionLanguage_LocalizesInstructionsAndLabels(string question, string instruction, string location)
    {
        var source = Hit("The sensor is in bay A.");
        var built = AnswerPromptBuilder.Build(question, [source], text => text.Length, 200,
            TestContext.Current.CancellationToken);

        Assert.StartsWith(instruction, built.Prompt!.System, StringComparison.Ordinal);
        Assert.Contains(AnswerPromptBuilder.NoAnswer, built.Prompt.System, StringComparison.Ordinal);
        Assert.Contains($"[1] Calibration · {location} 3", built.Prompt.User, StringComparison.Ordinal);
        Assert.Contains(question, built.Prompt.User, StringComparison.Ordinal);
        Assert.Same(source, Assert.Single(built.Citations).Source);
    }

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
        Assert.Equal("A ", AnswerText.Streaming("A [9", [first, second]));
        Assert.Equal("A ", AnswerText.Streaming("A [99]", [first, second]));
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
        Assert.Equal("Text ", AnswerText.Streaming("Text [1, ", sources));
    }

    private static SearchResult Hit(string text) => new([4], text, new(0, text.Length), [],
        new(0, text.Length, 3, 3), new(["Calibration"]), 1, RelevanceTier.High,
        new([], 0, 0, 0, 0, 0, 0, false, 0));
}
