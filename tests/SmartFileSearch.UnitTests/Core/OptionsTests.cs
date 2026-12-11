using AwesomeAssertions;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using Xunit;

namespace SmartFileSearch.UnitTests.Core;

public sealed class OptionsTests
{
    [Fact]
    public void Create_DefaultChunkingOptions_MatchesPlan()
    {
        var options = new ChunkingOptions();

        options.TargetWords.Should().Be(300);
        options.MinWords.Should().Be(200);
        options.MaxWords.Should().Be(500);
        options.MaxChars.Should().Be(6_000);
        options.Overlap.Should().Be(0.15);
        options.Validate().Should().BeEmpty();
    }

    [Fact]
    public void GetMaxChars_CustomWordLimitAndExplicitOverride_UsesConfiguredValue()
    {
        var options = new ChunkingOptions { MinWords = 20, TargetWords = 40, MaxWords = 75 };

        options.MaxChars.Should().Be(900);
        options.MaxChars = 412;
        options.MaxWords = 100;
        options.MaxChars.Should().Be(412);
        options.Validate().Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_NonPositiveMaxChars_ReportsCharacterLimit(int maxChars)
    {
        new ChunkingOptions { MaxChars = maxChars }.Validate().Should().ContainSingle()
            .Which.Should().Contain("MaxChars");
    }

    [Fact]
    public void Create_DefaultSearchAndRankingOptions_UsesCalibratedDefaults()
    {
        var options = new SearchOptions();

        options.Bm25K1.Should().Be(1.2);
        options.Bm25B.Should().Be(0.75);
        options.CandidateCount.Should().Be(200);
        options.Ranking.Bm25Weight.Should().Be(0.20);
        options.Ranking.CoverageWeight.Should().Be(0.35);
        options.Ranking.UnmatchedConceptWeight.Should().Be(0.50);
        options.Ranking.PhraseWeight.Should().Be(0.10);
        options.Ranking.ProximityWeight.Should().Be(0.10);
        options.Ranking.HeadingWeight.Should().Be(0.05);
        options.Ranking.TypoPenaltyWeight.Should().Be(0.05);
        options.Ranking.NegationBonusWeight.Should().Be(0.05);
        options.Ranking.NegationWindowTokens.Should().Be(3);
        options.Ranking.Validate().Should().BeEmpty();
        options.LowCoverageThreshold.Should().Be(0.34);
        options.MediumCoverageThreshold.Should().Be(0.5);
        options.HighCoverageThreshold.Should().Be(0.67);
        options.DedupOverlap.Should().Be(0.5);
        options.MaxExpansionsPerConcept.Should().Be(8);
        options.MaxExpansionsPerQuery.Should().Be(64);
        options.MaxConcepts.Should().Be(64);
        options.Validate().Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(4, 0)]
    [InlineData(5, 1)]
    [InlineData(7, 1)]
    [InlineData(8, 2)]
    [InlineData(15, 2)]
    public void GetMaxEdits_DefaultTermLengthLimits_UsesExpectedEditDistance(int length, int expectedEdits)
    {
        TypoOptions options = new SearchOptions().Typo;

        options.MaxCandidates.Should().Be(3);
        options.GetMaxEdits(length).Should().Be(expectedEdits);
        options.Validate().Should().BeEmpty();
    }

    [Theory]
    [InlineData(MatchKind.Exact, 1.0)]
    [InlineData(MatchKind.Morphological, 0.9)]
    [InlineData(MatchKind.Phrase, 1.0)]
    [InlineData(MatchKind.Synonym, 0.8)]
    [InlineData(MatchKind.Abbreviation, 0.8)]
    [InlineData(MatchKind.Translation, 0.75)]
    [InlineData(MatchKind.Typo, 0.6)]
    [InlineData(MatchKind.Related, 0.5)]
    [InlineData(MatchKind.Partial, 0.3)]
    public void GetMatchWeight_DefaultMatchKind_ReturnsExpectedWeight(MatchKind kind, double expectedWeight)
    {
        new SearchOptions().GetMatchWeight(kind).Should().Be(expectedWeight);
    }

    [Fact]
    public void GetMatchWeight_CustomWeights_UsesConfiguredValues()
    {
        var options = new SearchOptions { ExactWeight = 0.72, AbbreviationWeight = 0.64 };

        options.GetMatchWeight(MatchKind.Exact).Should().Be(0.72);
        options.GetMatchWeight(MatchKind.Phrase).Should().Be(0.72);
        options.GetMatchWeight(MatchKind.Abbreviation).Should().Be(0.64);
    }

    [Fact]
    public void GetMatchWeight_UnknownKind_RejectsKind()
    {
        var options = new SearchOptions();
        Action getWeight = () => _ = options.GetMatchWeight((MatchKind)int.MaxValue);

        getWeight.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("kind");
    }

    [Fact]
    public void Validate_EqualChunkSizesAndZeroOverlap_AcceptsBoundaries()
    {
        var options = new ChunkingOptions { MinWords = 300, TargetWords = 300, MaxWords = 300, Overlap = 0 };

        options.Validate().Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, 300, 500)]
    [InlineData(350, 300, 500)]
    [InlineData(200, 600, 500)]
    public void Validate_InvalidChunkSizes_ReportsBounds(int min, int target, int max)
    {
        var options = new ChunkingOptions { MinWords = min, TargetWords = target, MaxWords = max };

        options.Validate().Should().ContainSingle().Which.Should().Contain("MinWords <= TargetWords <= MaxWords");
    }

    [Theory]
    [InlineData(-0.001)]
    [InlineData(0.5)]
    [InlineData(double.NaN)]
    public void Validate_InvalidOverlap_ReportsHalfOpenBounds(double overlap)
    {
        new ChunkingOptions { Overlap = overlap }.Validate().Should().ContainSingle()
            .Which.Should().Contain("Overlap").And.Contain("[0, 0.5)");
    }

    [Fact]
    public void Validate_InvalidSearchAndNestedOptions_ReportsEachViolation()
    {
        var options = new SearchOptions
        {
            Bm25K1 = double.PositiveInfinity,
            Bm25B = -0.01,
            CandidateCount = 0,
            MaxConcepts = 0,
            MaxExpansionsPerConcept = 8,
            MaxExpansionsPerQuery = 7,
            ExactWeight = 1.01,
            MorphologicalWeight = -0.01,
            SynonymWeight = double.NaN,
            AbbreviationWeight = double.PositiveInfinity,
            TranslationWeight = double.NegativeInfinity,
            TypoWeight = 1.01,
            RelatedWeight = -0.01,
            PartialWeight = 1.01,
            DedupOverlap = 1.1,
            LowCoverageThreshold = -0.01,
            MediumCoverageThreshold = 1.2,
            HighCoverageThreshold = 1.1,
            Ranking = new RankingOptions { ProximityWeight = double.NaN },
            Typo = new TypoOptions { OneEditMinLength = 8, TwoEditsMinLength = 8, MaxCandidates = 0 },
        };

        var errors = options.Validate();

        errors.Should().HaveCount(21);
        foreach (var property in new[]
        {
            "Bm25K1", "Bm25B", "CandidateCount", "MaxConcepts", "MaxExpansionsPerQuery",
            "ExactWeight", "MorphologicalWeight", "SynonymWeight", "AbbreviationWeight", "TranslationWeight",
            "TypoWeight", "RelatedWeight", "PartialWeight", "DedupOverlap", "LowCoverageThreshold",
            "MediumCoverageThreshold", "HighCoverageThreshold",
            "Coverage thresholds", "ProximityWeight", "TwoEditsMinLength", "MaxCandidates",
        })
        {
            errors.Should().ContainSingle(error => error.Contains(property, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Validate_InvalidRankingWeights_ReportsEachWeight()
    {
        var options = new RankingOptions
        {
            Bm25Weight = double.NaN,
            CoverageWeight = -0.01,
            PhraseWeight = double.PositiveInfinity,
            ProximityWeight = 1.01,
            HeadingWeight = -0.01,
            TypoPenaltyWeight = 1.01,
            NegationBonusWeight = double.NaN,
            NegationWindowTokens = 0,
        };

        options.Validate().Should().Equal(
            "Bm25Weight must be in [0, 1].",
            "CoverageWeight must be in [0, 1].",
            "PhraseWeight must be in [0, 1].",
            "ProximityWeight must be in [0, 1].",
            "HeadingWeight must be in [0, 1].",
            "TypoPenaltyWeight must be in [0, 1].",
            "NegationBonusWeight must be in [0, 1].",
            "NegationWindowTokens must be positive.");
    }

    [Theory]
    [InlineData(0, 8, 3, "OneEditMinLength")]
    [InlineData(5, 4, 3, "TwoEditsMinLength")]
    [InlineData(5, 8, 0, "MaxCandidates")]
    public void Validate_InvalidTypoOptions_ReportsInvalidLimit(int oneEdit, int twoEdits, int candidates, string property)
    {
        var options = new TypoOptions { OneEditMinLength = oneEdit, TwoEditsMinLength = twoEdits, MaxCandidates = candidates };

        options.Validate().Should().ContainSingle().Which.Should().Contain(property);
    }

    [Fact]
    public void GetMaxEdits_CustomTermLengthLimits_UsesConfiguredBoundaries()
    {
        var options = new TypoOptions { OneEditMinLength = 6, TwoEditsMinLength = 10 };

        options.GetMaxEdits(5).Should().Be(0);
        options.GetMaxEdits(6).Should().Be(1);
        options.GetMaxEdits(9).Should().Be(1);
        options.GetMaxEdits(10).Should().Be(2);
    }

    [Fact]
    public void GetMaxEdits_NegativeTermLength_RejectsLength()
    {
        var options = new TypoOptions();
        Action getEdits = () => _ = options.GetMaxEdits(-1);

        getEdits.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("termLength");
    }
}
