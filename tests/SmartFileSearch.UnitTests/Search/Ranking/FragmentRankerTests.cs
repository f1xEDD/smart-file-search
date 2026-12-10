using System.Collections.Immutable;
using AwesomeAssertions;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Query;
using SmartFileSearch.Search.Ranking;
using Xunit;

namespace SmartFileSearch.UnitTests.Search.Ranking;

public sealed class FragmentRankerTests
{
    [Theory]
    [InlineData(SearchSensitivity.Low, MatchKind.Exact, 0.34, true)]
    [InlineData(SearchSensitivity.Medium, MatchKind.Morphological, 0.499, false)]
    [InlineData(SearchSensitivity.Medium, MatchKind.Typo, 0.50, true)]
    [InlineData(SearchSensitivity.High, MatchKind.Abbreviation, 0.67, true)]
    [InlineData(SearchSensitivity.High, MatchKind.Translation, 0.66, false)]
    [InlineData(SearchSensitivity.Low, MatchKind.Related, 0.9, false)]
    [InlineData(SearchSensitivity.Low, MatchKind.Partial, 0.9, false)]
    public void Rank_SensitivityAndEvidence_RequiresInclusiveThresholdAndQualifyingMatch(
        SearchSensitivity sensitivity, MatchKind kind, double weight, bool relevant)
    {
        const string text = "payments";
        var concept = new Concept(text, ConceptKind.Term, false,
            [new QueryExpansion(kind == MatchKind.Morphological ? "payment" : text, kind, weight)]);
        var results = Rank([concept], [Candidate(0, text)], query: new SearchQuery(text, Sensitivity: sensitivity));

        results.Should().HaveCount(relevant ? 1 : 0);
    }

    [Fact]
    public void Rank_Bm25Normalization_UsesAllCandidatesAndHandlesZero()
    {
        var normalized = Rank([Exact("alpha")], [Candidate(0, "alpha", bm25: 2), Candidate(1, "irrelevant", bm25: 4)]);
        var zero = Rank([Exact("alpha")], [Candidate(0, "alpha", bm25: 0)]);

        normalized.Should().ContainSingle().Which.Explanation.Bm25Contribution.Should().BeApproximately(0.175, 1e-12);
        zero.Should().ContainSingle().Which.Explanation.Bm25Contribution.Should().Be(0);
    }

    [Fact]
    public void Rank_ScoresWithinSameRoundedValue_UsesFragmentIdsAndRawScores()
    {
        var results = Rank([Exact("alpha")],
            [Candidate(5, "alpha", 10, 0.8000000002), Candidate(4, "alpha", 0, 0.8000000001), Candidate(6, "alpha", 20)],
            Bm25Only());

        results.Select(result => result.FragmentIds.Single()).Should().Equal(6, 4, 5);
        results[1].Score.Should().Be(0.8000000001);
        results[2].Score.Should().Be(0.8000000002);
    }

    [Fact]
    public void Rank_OverlapAboveHalf_DropsLowerScoredDuplicateBeforeApplyingResultLimit()
    {
        var results = Rank([Exact("alpha")],
            [
                Candidate(0, "alpha alpha ", 0, 0.9, next: 1),
                Candidate(1, "alpha alpha ", 6, 1),
                Candidate(2, "alpha other", 30, 0.8)
            ],
            Bm25Only(), new SearchQuery("alpha", MaxResults: 2));

        // Make the shared range greater than half of the smaller excerpt.
        var mostlyOverlapping = Rank([Exact("alpha")],
            [
                Candidate(0, "x alpha alpha", 0, 0.9, next: 1),
                Candidate(1, "alpha alpha", 2, 1),
                Candidate(2, "alpha other", 30, 0.8)
            ],
            Bm25Only(), new SearchQuery("alpha", MaxResults: 2));

        results[0].FragmentIds.Should().Equal(0, 1);
        mostlyOverlapping.Select(result => result.FragmentIds.Single()).Should().Equal(1, 2);
    }

    [Theory]
    [InlineData(6, 7)]
    [InlineData(7, 7)]
    [InlineData(6, 6)]
    public void Rank_OverlappingAndTouchingNeighbors_MergesContiguousTextWithMaximumScore(int rightStart, int firstEnd)
    {
        const string source = "alpha, alpha";
        var results = Rank([Exact("alpha")],
            [Candidate(0, source[..firstEnd], 0, 0.8, next: 1), Candidate(1, source[rightStart..], rightStart)],
            Bm25Only());

        var result = results.Should().ContainSingle().Which;
        result.FragmentIds.Should().Equal(0, 1);
        result.Text.Should().Be(source);
        result.Score.Should().Be(1);
    }

    [Fact]
    public void Rank_NeighborsSeparatedByGap_LeavesBothResults()
    {
        var results = Rank([Exact("alpha")], [Candidate(0, "alpha", next: 1), Candidate(1, "alpha", start: 6)]);

        results.Select(result => result.FragmentIds.Single()).Should().Equal(0, 1);
    }

    [Fact]
    public void Rank_BestRelativeScoreAndCoverage_AssignsThreeTiers()
    {
        var results = Rank([Exact("alpha"), Exact("beta"), Exact("gamma")],
            [
                Candidate(0, "alpha beta gamma", bm25: 1),
                Candidate(1, "alpha beta", start: 30, bm25: 0.8),
                Candidate(2, "alpha beta gamma", start: 60, bm25: 0.49)
            ],
            Bm25Only());

        results.Select(result => result.RelevanceTier).Should().Equal(RelevanceTier.High, RelevanceTier.Medium, RelevanceTier.Low);
    }

    [Fact]
    public void Rank_PhraseAcrossThreeSentences_SelectsDensestValidWindowAndKeepsUtf16Offsets()
    {
        const string text = "🧾 No evidence here. Alpha. Beta. Gamma. Final sentence.";
        var results = Rank([Exact("alpha beta gamma")], [Candidate(0, text)]);

        var result = results.Should().ContainSingle().Which;
        result.Text[result.SnippetRange.Start..result.SnippetRange.End].Should().Be("Alpha. Beta. Gamma.");
        var highlight = result.Highlights.Should().ContainSingle().Which;
        result.Text[highlight.Start..highlight.End].Should().Be("Alpha. Beta. Gamma");
    }

    private static SearchOptions Bm25Only() => new()
    {
        Ranking = new RankingOptions
        {
            Bm25Weight = 1, CoverageWeight = 0, PhraseWeight = 0, ProximityWeight = 0, HeadingWeight = 0,
            NegationBonusWeight = 0, TypoPenaltyWeight = 0
        }
    };

    private static Concept Exact(string word) => new(word, ConceptKind.Term, false, [new QueryExpansion(word, MatchKind.Exact, 1)]);

    private static IndexCandidate Candidate(int id, string text, long start = 0, double bm25 = 1, int? next = null) =>
        new(new Fragment(id, Guid.Empty, text, new SectionPath([]), "", new SourceLocation(start, start + text.Length),
            null, next, 0), bm25);

    private static ImmutableArray<SearchResult> Rank(ImmutableArray<Concept> concepts, ImmutableArray<IndexCandidate> candidates,
        SearchOptions? options = null, SearchQuery? query = null)
    {
        var selection = new QueryCandidateSelection(new ParsedQuery(concepts, []),
            new IndexCandidates(candidates, [.. concepts.Select(_ => 1d)]), new NegationMarkers(null, []));
        return new FragmentRanker(options ?? new SearchOptions()).Rank(selection, query ?? new SearchQuery("test"),
            TestContext.Current.CancellationToken);
    }
}
