using System.Collections.Immutable;
using AwesomeAssertions;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Analysis;
using SmartFileSearch.Search.Ranking;
using Xunit;

namespace SmartFileSearch.UnitTests.Search.Ranking;

public sealed class RankingFeatureTests
{
    [Theory]
    [InlineData(SearchFields.Stem, false)]
    [InlineData(SearchFields.Lemma, true)]
    public void Analyze_CachedMorphologyProjection_MatchesIndexTermsPositionsAndOffsets(string field, bool useLemmas)
    {
        const string text = "🧾 ПЛАТЕ́ЖА платежа. картой банковской. They can't refund ERR-1024, ISO 9001 or пол-лимона.";
        var expected = TextAnalyzer.Analyze(text, field);
        var exact = TextAnalyzer.Analyze(text, SearchFields.Exact);
        using var morphology = new TokenMorphology();

        var actual = morphology.Analyze(exact, useLemmas, TestContext.Current.CancellationToken);

        actual.Select(token => (token.Term, token.Position, token.StartOffset, token.EndOffset, token.Kind))
            .Should().Equal(expected.Select(token => (token.Term, token.Position, token.StartOffset, token.EndOffset, token.Kind)));
    }

    [Fact]
    public void Evaluate_CoverageAndHeading_WeightConceptsOnceAndIncludeUnmatchedConceptsInDenominator()
    {
        var query = new ParsedQuery([
            new Concept("alpha", ConceptKind.Term, false,
                [new QueryExpansion("alpha", MatchKind.Exact, 1), new QueryExpansion("apple", MatchKind.Synonym, 0.8)]),
            Exact("beta"),
            Exact("gamma")
        ], [Exact("excluded")]);

        var (context, features) = Prepare(query, "apple apple", "beta beta", [3, 1, 2]);

        Value(RankingFeatureKind.Bm25).Should().Be(0.4);
        Value(RankingFeatureKind.Coverage).Should().BeApproximately((3 * 0.8 + 1) / 6, 1e-12);
        Value(RankingFeatureKind.Heading).Should().BeApproximately(1d / 6, 1e-12);
        Value(RankingFeatureKind.Phrase).Should().Be(0);
        Value(RankingFeatureKind.Proximity).Should().Be(0);
        context.Matches.Where(match => match.InHeading).Should().OnlyContain(match => match.Offsets.End == 0);

        double Value(RankingFeatureKind kind) => features[kind].Evaluate(context, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("alpha beta alpha beta", 0.5, 1)]
    [InlineData("alpha filler filler beta alpha filler gamma", 0, 0.75)]
    [InlineData("beta alpha gamma", 0, 1)]
    [InlineData("alpha alpha", 0, 0)]
    [InlineData("alpha beta gamma", 1, 1)]
    [InlineData("unrelated words", 0, 0)]
    public void Evaluate_PhraseAndProximityWithRepeatedWords_MeasurePairsAndSmallestWindow(
        string text, double phrase, double proximity)
    {
        var query = new ParsedQuery([Exact("alpha"), Exact("beta"), Exact("gamma")], []);
        var token = TestContext.Current.CancellationToken;
        var (context, features) = Prepare(query, text, "", [1, 1, 1]);
        features[RankingFeatureKind.Phrase].Evaluate(context, token).Should().Be(phrase);
        features[RankingFeatureKind.Proximity].Evaluate(context, token).Should().Be(proximity);
    }

    [Theory]
    [InlineData(ConceptKind.Phrase, MatchKind.Phrase, "prefix. Банк Карта.", true)]
    [InlineData(ConceptKind.Phrase, MatchKind.Phrase, "Банк и Карта.", false)]
    [InlineData(ConceptKind.Term, MatchKind.Exact, "prefix. Банк Карта.", true)]
    [InlineData(ConceptKind.Term, MatchKind.Exact, "Карта Банк.", false)]
    public void Match_MultiwordConcept_ChecksConsecutivePositionsAndOriginalOffsets(
        ConceptKind conceptKind, MatchKind matchKind, string text, bool matched)
    {
        var query = new ParsedQuery([
            new Concept("банк карта", conceptKind, false, [new QueryExpansion("банк карта", matchKind, 1)])
        ], []);
        var token = TestContext.Current.CancellationToken;
        var (context, features) = Prepare(query, text, "", [1]);

        if (matched)
        {
            var match = context.Matches.Should().ContainSingle().Which;
            match.TokenPosition.Should().Be(1);
            text[match.Offsets.Start..match.Offsets.End].Should().Be("Банк Карта");
            match.Expansion.Kind.Should().Be(matchKind);
        }
        else
        {
            context.Matches.Should().BeEmpty();
        }

        features[RankingFeatureKind.Phrase].Evaluate(context, token).Should().Be(matched ? 1 : 0);
    }

    [Fact]
    public void Evaluate_ProximityWithOverlappingMultiwordOccurrences_CoversCompleteSpans()
    {
        var query = new ParsedQuery([Exact("bank card"), Exact("card account")], []);
        var (context, features) = Prepare(query, "bank card account", "", [1, 1]);

        features[RankingFeatureKind.Proximity].Evaluate(context, TestContext.Current.CancellationToken)
            .Should().BeApproximately(2d / 3, 1e-12);
    }

    [Theory]
    [InlineData("beta filler gamma delta")]
    [InlineData("gamma delta beta")]
    public void Evaluate_RelatedMultiwordMatch_DoesNotContributeToPhrase(string text)
    {
        var alpha = Exact("alpha") with
        {
            Expansions = [new QueryExpansion("alpha", MatchKind.Exact, 1), new QueryExpansion("gamma delta", MatchKind.Related, 0.5)]
        };
        var query = new ParsedQuery([alpha, Exact("beta")], []);
        var (context, features) = Prepare(query, text, "", [1, 1]);

        context.Matches.Should().Contain(match => match.ConceptIndex == 0 && match.Expansion.Kind == MatchKind.Related);
        features[RankingFeatureKind.Phrase].Evaluate(context, TestContext.Current.CancellationToken).Should().Be(0);
    }

    [Theory]
    [InlineData("alpha beta", "gamma", 1)]
    [InlineData("alpha filler beta", "alpha beta gamma", 2d / 3)]
    [InlineData("alpha", "beta gamma", 0)]
    public void Evaluate_HeadingMatches_UsesOnlyBodyForProximity(string text, string heading, double expected)
    {
        var query = new ParsedQuery([Exact("alpha"), Exact("beta"), Exact("gamma")], []);
        var (context, features) = Prepare(query, text, heading, [1, 1, 1]);

        features[RankingFeatureKind.Proximity].Evaluate(context, TestContext.Current.CancellationToken)
            .Should().BeApproximately(expected, 1e-12);
    }

    [Theory]
    [InlineData("Отсутствии двух разных платежей и товар", "", 0.5)]
    [InlineData("Отсутствии сразу двух разных платежей и товар", "", 0)]
    [InlineData("платежей", "отсутствие", 0)]
    [InlineData("платежей товар без", "", 1)]
    public void Evaluate_MultiConceptNegation_UsesLemmaDistanceAndDoesNotCrossFields(
        string text, string heading, double expected)
    {
        var query = new ParsedQuery([Exact("платежей") with { IsNegated = true }, Exact("товар") with { IsNegated = true }], []);
        var (context, features) = Prepare(query, text, heading, [1, 1], ["отсутствие", "без"]);

        features[RankingFeatureKind.Negation].Evaluate(context, TestContext.Current.CancellationToken).Should().Be(expected);
    }

    [Theory]
    [InlineData("out of payment", 1)]
    [InlineData("out payment", 0)]
    [InlineData("out of other old deferred payment", 0)]
    public void Evaluate_MultiwordNegationMarker_RequiresTheWholeMarkerWithinWindow(string text, double expected)
    {
        var query = new ParsedQuery([Exact("payment") with { IsNegated = true }], []);
        var (context, features) = Prepare(query, text, "", [1], ["out of"]);

        features[RankingFeatureKind.Negation].Evaluate(context, TestContext.Current.CancellationToken).Should().Be(expected);
    }

    [Fact]
    public void Evaluate_TypoPenalty_CountsOnlyBestMatchesAndCapsAtFour()
    {
        var typoConcepts = Enumerable.Range(0, 7).Select(i => new Concept($"error{i}", ConceptKind.Term, false,
            [new QueryExpansion($"word{i}", MatchKind.Typo, 0.6), new QueryExpansion($"word{i}x", MatchKind.Exact, 1)]));
        var query = new ParsedQuery([.. typoConcepts], []);
        var token = TestContext.Current.CancellationToken;

        var (bestContext, bestFeatures) = Prepare(query, "word0 word0x word1 word1 word1", "", [1, 1, 1, 1, 1, 1, 1]);
        var (capContext, capFeatures) = Prepare(query, "word0 word1 word2 word3 word4 word5 word6", "", [1, 1, 1, 1, 1, 1, 1]);

        bestFeatures[RankingFeatureKind.TypoPenalty].Evaluate(bestContext, token).Should().Be(1);
        capFeatures[RankingFeatureKind.TypoPenalty].Evaluate(capContext, token).Should().Be(4);
    }

    [Fact]
    public void Match_PartialGramsAcrossWords_RequiresThresholdOnASingleWord()
    {
        const string text = "abcdefghij lmnopqrstuv abcdefghijklmnqqqq";
        var query = new ParsedQuery([new Concept("abcdefghijklmnop", ConceptKind.Term, false,
            [new QueryExpansion("abcdefghijklmnop", MatchKind.Partial, 0.3)])], []);

        var (context, _) = Prepare(query, text, "", [1]);

        var occurrence = context.Matches.Should().ContainSingle().Which;
        occurrence.Expansion.Kind.Should().Be(MatchKind.Partial);
        text[occurrence.Offsets.Start..occurrence.Offsets.End].Should().Be("abcdefghijklmnqqqq");
    }

    private static Concept Exact(string word) => new(word, ConceptKind.Term, false, [new QueryExpansion(word, MatchKind.Exact, 1)]);

    private static (RankingContext, RankingFeatures) Prepare(ParsedQuery query, string text, string heading,
        ImmutableArray<double> idf, ImmutableArray<string> markers = default)
    {
        var token = TestContext.Current.CancellationToken;
        var fragment = new Fragment(0, Guid.Empty, text, new SectionPath([]), heading, new SourceLocation(0, text.Length),
            null, null, 0);
        var negationMarkers = new NegationMarkers(null, markers);
        using var matcher = new FragmentMatcher(query, negationMarkers, token);
        var evidence = matcher.Match(fragment, query.Concepts.Length, token);
        return (new RankingContext(query, new IndexCandidate(fragment, 1), 0.4, idf, evidence.Matches, negationMarkers),
            new RankingFeatures(evidence, negationWindow: 3));
    }
}
