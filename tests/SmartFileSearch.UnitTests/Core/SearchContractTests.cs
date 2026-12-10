using System.Collections.Immutable;
using AwesomeAssertions;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using Xunit;

namespace SmartFileSearch.UnitTests.Core;

public sealed class SearchContractTests
{
    private static readonly SearchDiagnostics Timings = new(default, default, default, default, default);
    private static readonly NegationMarkers MergedMarkers = new(null, ["не", "not"]);

    [Fact]
    public void Create_QueryWithMixedConcepts_PreservesOrderKindsNegationAndTypedExclusions()
    {
        var negatedTerm = new Concept("delivered", ConceptKind.Term, true, [new("deliver", MatchKind.Morphological, 0.9)]);
        var phrase = new Concept("vending machine", ConceptKind.Phrase, false, []);
        var identifier = new Concept("ERR-1024", ConceptKind.Identifier, false, []);
        var number = new Concept("42", ConceptKind.Identifier, false, []);
        var excluded = new Concept("refunded", ConceptKind.Term, false, [new("refund", MatchKind.Morphological, 0.9)]);

        var result = new ParsedQuery([negatedTerm, phrase, identifier, number], [excluded], []);

        result.Concepts.Select(concept => (concept.Original, concept.Kind, concept.IsNegated)).Should().Equal(
            ("delivered", ConceptKind.Term, true),
            ("vending machine", ConceptKind.Phrase, false),
            ("ERR-1024", ConceptKind.Identifier, false),
            ("42", ConceptKind.Identifier, false));
        result.Exclusions.Should().ContainSingle().Which.Expansions.Should().Equal(
            new QueryExpansion("refund", MatchKind.Morphological, 0.9));
    }

    [Fact]
    public void Create_RankingContextWithCandidateAndMatches_PreservesFragmentRelativeEvidence()
    {
        var expansion = new QueryExpansion("pay", MatchKind.Morphological, 0.9);
        var query = new ParsedQuery([new("payment", ConceptKind.Term, true, [expansion])], [], []);
        var fragment = new Fragment(1, Guid.NewGuid(), "not paying", new SectionPath([]), "not paying",
            new SourceLocation(100, 110), 0, 2, 2);
        var candidate = new IndexCandidate(fragment, 1.5);
        var match = new TermMatch(0, expansion, 1, new TextRange(4, 10), true);

        var context = new RankingContext(query, candidate, 0.75, [2.5], [match], MergedMarkers);

        TermMatch evidence = context.Matches.Should().ContainSingle().Which;
        context.Query.Concepts[evidence.ConceptIndex].IsNegated.Should().BeTrue();
        context.Query.Concepts[evidence.ConceptIndex].Expansions.Should().ContainSingle().Which.Should().BeSameAs(evidence.Expansion);
        context.Candidate.Fragment.Text[evidence.Offsets.Start..evidence.Offsets.End].Should().Be("paying");
        evidence.TokenPosition.Should().Be(1);
        evidence.InHeading.Should().BeTrue();
        context.NegationMarkers.Should().BeSameAs(MergedMarkers);
        context.ConceptIdfWeights.Should().Equal(2.5);
    }

    [Fact]
    public void Create_CandidateWeights_PreservesProvidedConceptOrder()
    {
        var candidates = new IndexCandidates([], [2.5, 1.0, 3.0]);

        candidates.ConceptIdfWeights.Should().Equal(2.5, 1.0, 3.0);
        (candidates with { ConceptIdfWeights = [3.0] }).ConceptIdfWeights.Should().Equal(3.0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Create_InvalidConceptWeight_RejectsConstructionAndCopy(double weight)
    {
        var candidates = new IndexCandidates([], [1]);
        Action invalidConstruction = () => _ = new IndexCandidates([], [weight]);
        Action invalidCopy = () => _ = candidates with { ConceptIdfWeights = [weight] };

        invalidConstruction.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(IndexCandidates.ConceptIdfWeights));
        invalidCopy.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(IndexCandidates.ConceptIdfWeights));
    }

    [Fact]
    public void Create_NoticesAndNegationExplanation_PreservesCodesArgumentsAndContribution()
    {
        QueryNotice[] notices =
        [
            new(QueryNoticeCode.Truncated, ["64"]),
            new(QueryNoticeCode.EmptyQuery, []),
            new(QueryNoticeCode.StopWordsOnly, []),
            new(QueryNoticeCode.UnknownSyntax, ["?"])
        ];

        var query = new ParsedQuery([], [], [.. notices]);
        var response = new SearchResponse([], true, Timings, query.Notices);
        var explanation = new MatchExplanation([], 0.2, 0.3, 0, 0, 0, 0, true, 0.05);

        response.Notices.Select(notice => notice.Code).Should().Equal(
            QueryNoticeCode.Truncated, QueryNoticeCode.EmptyQuery, QueryNoticeCode.StopWordsOnly, QueryNoticeCode.UnknownSyntax);
        response.Notices[0].Args.Should().Equal("64");
        response.Notices[3].Args.Should().Equal("?");
        explanation.NegationConsidered.Should().BeTrue();
        explanation.NegationContribution.Should().Be(0.05);
    }

    [Fact]
    public void With_DefaultSearchArrays_NormalizesToEmpty()
    {
        var notice = new QueryNotice(QueryNoticeCode.EmptyQuery, default);
        var concept = new Concept("42", ConceptKind.Identifier, false, default);
        var parsed = new ParsedQuery(default, default, default);
        var response = new SearchResponse(default, true, Timings, default);
        var candidates = new IndexCandidates(default, default);
        var fragment = new Fragment(0, Guid.Empty, "", new SectionPath([]), "", new SourceLocation(0, 0), null, null, 0);
        var ranking = new RankingContext(parsed, new IndexCandidate(fragment, 0), 0, default, default, MergedMarkers);
        var explanation = new MatchExplanation(default, 0, 0, 0, 0, 0, 0, false, 0);

        AssertEmpty(notice.Args);
        AssertEmpty(concept.Expansions);
        AssertEmpty(parsed.Concepts);
        AssertEmpty(parsed.Exclusions);
        AssertEmpty(parsed.Notices);
        AssertEmpty(response.Results);
        AssertEmpty(response.Notices);
        AssertEmpty(candidates.Candidates);
        AssertEmpty(candidates.ConceptIdfWeights);
        AssertEmpty(ranking.ConceptIdfWeights);
        AssertEmpty(ranking.Matches);
        AssertEmpty(explanation.ConceptMatches);
        AssertEmpty((notice with { Args = default }).Args);
        AssertEmpty((concept with { Expansions = default }).Expansions);
        ParsedQuery copiedQuery = parsed with { Concepts = default, Exclusions = default, Notices = default };
        AssertEmpty(copiedQuery.Concepts);
        AssertEmpty(copiedQuery.Exclusions);
        AssertEmpty(copiedQuery.Notices);
        SearchResponse copiedResponse = response with { Results = default, Notices = default };
        AssertEmpty(copiedResponse.Results);
        AssertEmpty(copiedResponse.Notices);
        IndexCandidates copiedCandidates = candidates with { Candidates = default, ConceptIdfWeights = default };
        AssertEmpty(copiedCandidates.Candidates);
        AssertEmpty(copiedCandidates.ConceptIdfWeights);
        RankingContext copiedRanking = ranking with { Matches = default, ConceptIdfWeights = default };
        AssertEmpty(copiedRanking.ConceptIdfWeights);
        AssertEmpty(copiedRanking.Matches);
        AssertEmpty((explanation with { ConceptMatches = default }).ConceptMatches);
    }

    private static void AssertEmpty<T>(ImmutableArray<T> values)
    {
        values.IsDefault.Should().BeFalse();
        values.Should().BeEmpty();
    }
}
