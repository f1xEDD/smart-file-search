using SmartFileSearch.Search.Evaluation;
using Xunit;

namespace SmartFileSearch.UnitTests.Search;

public sealed class AnchorScoringTests
{
    [Fact]
    [Trait("AC", "AC-17")]
    public void Score_FewerThanFiveRelevantJudgments_NormalizesByRelevantCount()
    {
        var result = AnchorScoring.Score([new("doc", "first and second")],
            [new("doc", "first", 1), new("doc", "second", 2), new("doc", "third", 3)]);

        Assert.Equal(2d / 3, result.Metrics.PrecisionAt5Normalized);
        Assert.Equal(0.2, result.Metrics.PrecisionAt5);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [Trait("AC", "AC-17")]
    public void Score_AtLeastFiveRelevantJudgments_NormalizesByFiveAndUsesTopFive(int relevantCount)
    {
        var judgments = Enumerable.Range(1, relevantCount).Select(i => new Judgment("doc", $"anchor-{i}", 1));
        RankedExcerpt[] hits =
        [
            new("doc", "anchor-1"), new("doc", "anchor-2"), new("doc", "irrelevant"),
            new("doc", "irrelevant"), new("doc", "anchor-3"), new("doc", "anchor-4")
        ];

        Assert.Equal(0.6, AnchorScoring.Score(hits, judgments).Metrics.PrecisionAt5Normalized);
    }

    [Fact]
    [Trait("AC", "AC-17")]
    public void Score_RepeatedAnchor_CountsItOnce()
    {
        var result = AnchorScoring.Score([new("doc", "first anchor"), new("doc", "first\nanchor")],
            [new("doc", "first anchor", 1), new("doc", "missing anchor", 2)]);

        Assert.Equal(0.5, result.Metrics.PrecisionAt5Normalized);
    }

    [Fact]
    [Trait("AC", "AC-17")]
    public void Score_GradeZeroJudgment_ExcludesItFromNumeratorAndDenominator()
    {
        Judgment[] judgments = [new("doc", "relevant", 1), new("doc", "distractor", 0)];

        Assert.Equal(0d, AnchorScoring.Score([new("doc", "distractor")], judgments).Metrics.PrecisionAt5Normalized);
        Assert.Equal(1d, AnchorScoring.Score([new("doc", "relevant")], judgments).Metrics.PrecisionAt5Normalized);
    }

    [Fact]
    [Trait("AC", "AC-17")]
    public void Mean_NoAnswerQuery_ExcludesItFromNormalizedPrecision()
    {
        var noAnswer = AnchorScoring.Score([], []).Metrics;
        var answerable = AnchorScoring.Score([new("doc", "relevant")], [new("doc", "relevant", 1)]).Metrics;

        Assert.Null(noAnswer.PrecisionAt5Normalized);
        Assert.Equal(1d, QualityMetrics.Mean([noAnswer, answerable]).PrecisionAt5Normalized);
    }
}
