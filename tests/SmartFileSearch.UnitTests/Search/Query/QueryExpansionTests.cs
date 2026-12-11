using AwesomeAssertions;
using Lucene.Net.Search;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Analysis;
using SmartFileSearch.Search.Indexing;
using SmartFileSearch.Search.Query;
using SmartFileSearch.Search.Thesaurus;
using Xunit;

namespace SmartFileSearch.UnitTests.Search.Query;

public sealed class QueryExpansionTests
{
    [Fact]
    [Trait("AC", "AC-24")]
    public void Expand_ReverseAbbreviations_RespectsBothBudgetsAndKeepsRequiredForms()
    {
        const string fullName = "гидравлическая станция";
        var options = new SearchOptions { MaxExpansionsPerConcept = 3, MaxExpansionsPerQuery = 4 };
        var snapshot = QueryParserTests.Snapshot(
            new("ГС", [fullName], ThesaurusRelationType.Abbreviation, 0.95, ThesaurusDirection.Forward),
            new("ГСТ", [fullName], ThesaurusRelationType.Abbreviation, 0.9, ThesaurusDirection.Forward));
        using var index = new LuceneDocumentIndex(Path.GetTempPath());
        var token = TestContext.Current.CancellationToken;
        var parser = new QueryParser(options);
        var pipeline = new QueryPipeline(index, options);
        var context = new ExpansionContext(Guid.Empty, SearchMode.Smart, snapshot);
        var parsed = parser.Parse(new SearchQuery("гидравлические станции"), snapshot, token);
        var longer = parser.Parse(new SearchQuery("гидравлические станции насосы"), snapshot, token);

        var result = pipeline.Expand(context, parsed, null, token);
        var limited = pipeline.Expand(context, longer, null, token);

        var forms = result.Concepts.Should().ContainSingle().Which.Expansions;
        forms.Select(form => form.Kind).Should().Equal(MatchKind.Exact, MatchKind.Morphological, MatchKind.Abbreviation);
        forms[^1].Should().Be(new QueryExpansion("ГС", MatchKind.Abbreviation, 0.8, "test"));
        limited.Concepts.Should().HaveCount(2);
        limited.Concepts.SelectMany(concept => concept.Expansions).Select(form => form.Kind)
            .Should().Equal(MatchKind.Exact, MatchKind.Morphological, MatchKind.Exact, MatchKind.Morphological);
    }

    [Fact]
    [Trait("AC", "AC-24")]
    public void Lookup_OverlappingImplicitReverse_KeepsDeclaredWeightInSameLayer()
    {
        const string fullName = "гидравлическая станция";
        var snapshot = QueryParserTests.Snapshot(
            new("ГСТ", [fullName], ThesaurusRelationType.Abbreviation, 0.6, ThesaurusDirection.Forward),
            new(fullName, ["ГСТ"], ThesaurusRelationType.Abbreviation, 0.7, ThesaurusDirection.Forward));
        var index = ThesaurusIndex.ForSnapshot(snapshot, TestContext.Current.CancellationToken);

        index.Lookup("ГСТ").Should().ContainSingle().Which.Weight.Should().Be(0.6);
        index.Lookup(fullName).Should().ContainSingle().Which.Weight.Should().Be(0.7);
    }

    [Fact]
    [Trait("AC", "AC-24")]
    public void Expand_TypoThesaurusOutputs_AreWeightedOnceAndRespectBothBudgets()
    {
        var snapshot = QueryParserTests.Snapshot(
            new("foobar", ["primer", "manual", "guide"], ThesaurusRelationType.Translation, 0.75, ThesaurusDirection.Forward),
            new("manual", ["handbook"], ThesaurusRelationType.Synonym, 0.8, ThesaurusDirection.Forward),
            new("bazbar", ["reference"], ThesaurusRelationType.Related, 0.5, ThesaurusDirection.Forward));
        using var index = new LuceneDocumentIndex(Path.GetTempPath());
        var token = TestContext.Current.CancellationToken;
        var parsed = new QueryParser().Parse(new SearchQuery("foobr bazbr"), snapshot, token);
        parsed = parsed with
        {
            Concepts =
            [
                parsed.Concepts[0] with { Expansions = parsed.Concepts[0].Expansions.Add(new("foobar", MatchKind.Typo, 0.6)) },
                parsed.Concepts[1] with { Expansions = parsed.Concepts[1].Expansions.Add(new("bazbar", MatchKind.Typo, 0.6)) }
            ]
        };
        var context = new ExpansionContext(Guid.Empty, SearchMode.Smart, snapshot);
        var unrestricted = new QueryPipeline(index).Expand(context, parsed, null, token);
        var options = new SearchOptions { MaxExpansionsPerConcept = 4, MaxExpansionsPerQuery = 7 };
        var pipeline = new QueryPipeline(index, options);

        var single = pipeline.Expand(context, parsed with { Concepts = [parsed.Concepts[0]] }, null, token);
        var combined = pipeline.Expand(context, parsed, null, token);

        var translations = unrestricted.Concepts[0].Expansions.Where(form => form.Kind == MatchKind.Translation);
        translations.Select(form => form.Term).Should().Equal("guide", "manual", "primer");
        foreach (var translation in translations)
        {
            translation.Weight.Should().BeApproximately(0.45, 1e-10);
            translation.Source.Should().Be("test");
        }
        unrestricted.Concepts[0].Expansions.Should().NotContain(form => form.Term == "handbook");
        unrestricted.Concepts[1].Expansions.Should().Contain(form => form.Term == "reference" && form.Kind == MatchKind.Related);
        single.Concepts.Single().Expansions.Select(form => form.Term).Should().Equal("foobr", "foobr", "foobar", "guide");
        combined.Concepts.SelectMany(concept => concept.Expansions).Select(form => form.Term).Should()
            .Equal("foobr", "foobr", "foobar", "guide", "bazbr", "bazbr", "bazbar");
    }

    [Fact]
    [Trait("AC", "AC-24")]
    public void Expand_ChainOfDirectEdges_UsesOriginalAndMorphologyWithoutTransitiveNeighbors()
    {
        var snapshot = QueryParserTests.Snapshot(
            new("payment", ["invoice"], ThesaurusRelationType.Translation, 0.73, ThesaurusDirection.Forward),
            new("invoice", ["receipt"], ThesaurusRelationType.Synonym, 0.8, ThesaurusDirection.Forward));
        using var index = new LuceneDocumentIndex(Path.GetTempPath());
        var token = TestContext.Current.CancellationToken;
        var parsed = new QueryParser().Parse(new SearchQuery("payments"), snapshot, token);
        var expanded = new QueryPipeline(index).Expand(new ExpansionContext(Guid.Empty, SearchMode.Smart, snapshot),
            parsed, null, token);

        var forms = expanded.Concepts.Should().ContainSingle().Which.Expansions;
        forms.Should().Contain(new QueryExpansion("payment", MatchKind.Morphological, 0.9));
        forms.Should().Contain(new QueryExpansion("invoice", MatchKind.Translation, 0.73, "test"));
        forms.Should().NotContain(expansion => expansion.Term == "receipt");
    }

    [Fact]
    [Trait("AC", "AC-24")]
    public void Expand_ThesaurusSourceMatchesOnlyAStem_DoesNotFollowRelation()
    {
        var snapshot = QueryParserTests.Snapshot(
            new ThesaurusRelation("relat", ["connect"], ThesaurusRelationType.Related, 0.5, ThesaurusDirection.Forward));
        using var index = new LuceneDocumentIndex(Path.GetTempPath());
        var token = TestContext.Current.CancellationToken;
        var parsed = new QueryParser().Parse(new SearchQuery("relational"), snapshot, token);

        var expanded = new QueryPipeline(index).Expand(new ExpansionContext(Guid.Empty, SearchMode.Smart, snapshot),
            parsed, null, token);

        var forms = expanded.Concepts.Single().Expansions;
        forms.Should().Contain(form => form.Kind == MatchKind.Morphological && form.Term == "relat");
        forms.Should().NotContain(form => form.Kind == MatchKind.Related);
    }

    [Fact]
    [Trait("AC", "AC-24")]
    public void Expand_ManyVariants_AppliesBothBudgetsAndDeterministicOrdering()
    {
        var options = new SearchOptions();
        string[] terms = ["sourceaa", "sourcebb", "sourcecc", "sourcedd", "sourceee", "sourceff", "sourcegg",
            "sourcehh", "sourceii", "sourcejj"];
        string[] targets = ["variantzz", "variantyy", "variantxx", "variantww", "variantvv", "variantuu",
            "varianttt", "variantss", "variantrr", "variantqq"];
        var snapshot = QueryParserTests.Snapshot([.. terms.Select(term => new ThesaurusRelation(term, [.. targets],
            ThesaurusRelationType.Synonym, 0.8, ThesaurusDirection.Forward))]);
        using var index = new LuceneDocumentIndex(Path.GetTempPath());
        var token = TestContext.Current.CancellationToken;
        var parser = new QueryParser(options);
        var pipeline = new QueryPipeline(index, options);
        var context = new ExpansionContext(Guid.Empty, SearchMode.Smart, snapshot);
        ParsedQuery parsed = parser.Parse(new SearchQuery(string.Join(' ', terms)), snapshot, token);
        ParsedQuery expanded = pipeline.Expand(context, parsed, null, token);
        ParsedQuery single = pipeline.Expand(context, parsed with { Concepts = [parsed.Concepts[0]] }, null, token);

        expanded.Concepts.SelectMany(concept => concept.Expansions).Should().HaveCount(64);
        expanded.Concepts.Should().OnlyContain(concept => concept.Expansions.Length <= 8);
        single.Concepts.Single().Expansions.Should().HaveCount(8);
        foreach (Concept concept in expanded.Concepts)
        {
            concept.Expansions.Should().Equal(concept.Expansions.OrderByDescending(form => form.Weight)
                .ThenBy(form => form.Kind).ThenBy(form => form.Term, StringComparer.Ordinal));
            concept.Expansions.Should().Contain(form => form.Kind == MatchKind.Exact && form.Term == concept.Original);
        }

        var repeated = pipeline.Expand(context, parsed, null, token);
        repeated.Concepts.Select(concept => concept.Expansions.ToArray()).Should()
            .BeEquivalentTo(expanded.Concepts.Select(concept => concept.Expansions.ToArray()), config =>
                config.WithStrictOrdering());
    }

    [Fact]
    [Trait("AC", "AC-22")]
    public void Expand_ExclusionOutsideGlobalBudget_KeepsPositiveAndExcludedMorphology()
    {
        var options = new SearchOptions { MaxExpansionsPerConcept = 3, MaxExpansionsPerQuery = 3 };
        var snapshot = QueryParserTests.Snapshot();
        using var index = new LuceneDocumentIndex(Path.GetTempPath());
        var token = TestContext.Current.CancellationToken;
        var parser = new QueryParser(options);
        var pipeline = new QueryPipeline(index, options);
        var context = new ExpansionContext(Guid.Empty, SearchMode.Smart, snapshot);

        var positiveOnly = pipeline.Expand(context, parser.Parse(new SearchQuery("payments"), snapshot, token), null, token);
        var withExclusion = pipeline.Expand(context,
            parser.Parse(new SearchQuery("payments -customers"), snapshot, token), null, token);

        withExclusion.Concepts.Single().Expansions.Should().Equal(positiveOnly.Concepts.Single().Expansions);
        withExclusion.Concepts.Single().Expansions.Should().HaveCount(3).And.Contain(form => form.Kind == MatchKind.Partial);
        withExclusion.Exclusions.Single().Expansions.Should().Contain(form => form.Kind == MatchKind.Exact)
            .And.Contain(form => form.Kind == MatchKind.Morphological);
    }

    [Fact]
    public void Expand_RequiredFormsExceedBothBudgets_KeepsEveryLiteralAndMorphologicalForm()
    {
        var options = new SearchOptions { MaxExpansionsPerConcept = 1, MaxExpansionsPerQuery = 1 };
        var snapshot = QueryParserTests.Snapshot();
        using var index = new LuceneDocumentIndex(Path.GetTempPath());
        var token = TestContext.Current.CancellationToken;
        var parsed = new QueryParser(options).Parse(new SearchQuery("payments customers \"credit card\""), snapshot, token);

        var expanded = new QueryPipeline(index, options).Expand(new ExpansionContext(Guid.Empty, SearchMode.Smart, snapshot),
            parsed, null, token);

        expanded.Concepts[0].Expansions.Select(form => form.Kind).Should().Equal(MatchKind.Exact, MatchKind.Morphological);
        expanded.Concepts[1].Expansions.Select(form => form.Kind).Should().Equal(MatchKind.Exact, MatchKind.Morphological);
        expanded.Concepts[2].Expansions.Select(form => form.Kind).Should().Equal(MatchKind.Phrase, MatchKind.Morphological);
    }

    [Fact]
    [Trait("AC", "AC-24")]
    public void ForSnapshot_SameAndEqualSnapshots_CachesByReference()
    {
        var snapshot = QueryParserTests.Snapshot();
        var copy = snapshot with { };
        var token = TestContext.Current.CancellationToken;

        var first = ThesaurusIndex.ForSnapshot(snapshot, token);

        ThesaurusIndex.ForSnapshot(snapshot, token).Should().BeSameAs(first);
        ThesaurusIndex.ForSnapshot(copy, token).Should().NotBeSameAs(first);
    }

    [Fact]
    [Trait("AC", "AC-06")]
    public void GetLemmas_InflectedAndCompoundMarkers_ProducesLemmaFormsAndPreservesPhrasePositions()
    {
        var snapshot = new ThesaurusSnapshot([], [],
            new NegationMarkers(null, ["отсутствии", "без выдачи", "отсутствие", "без выдачи"]));

        var markers = QueryNegation.GetLemmas(snapshot, TestContext.Current.CancellationToken).Markers;

        markers.Should().Contain("отсутствие").And.Contain("без выдача");
        markers.Should().NotContain("отсутствии").And.NotContain("выдача");
        markers.Should().Equal(markers.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("AC", "AC-06")]
    public void GetLemmas_SameAndEqualSnapshots_CachesByReference()
    {
        var snapshot = new ThesaurusSnapshot([], [], new NegationMarkers(null, ["отсутствии"]));
        var copy = snapshot with { };
        var token = TestContext.Current.CancellationToken;

        var first = QueryNegation.GetLemmas(snapshot, token);

        QueryNegation.GetLemmas(snapshot, token).Should().BeSameAs(first);
        QueryNegation.GetLemmas(copy, token).Should().NotBeSameAs(first);
    }

    [Theory]
    [InlineData("refund", true)]
    [InlineData("funds", false)]
    [Trait("AC", "AC-23")]
    public async Task ExpandAsync_PartialStage_SharesIndexAnalyzerAndStartsAtSixCharacters(string word, bool expands)
    {
        var stage = new PartialExpansionStage(new SearchOptions());
        var snapshot = QueryParserTests.Snapshot();
        var token = TestContext.Current.CancellationToken;
        var parsed = new QueryParser().Parse(new SearchQuery(word), snapshot, token);

        var result = await stage.ExpandAsync(new ExpansionContext(Guid.Empty, SearchMode.Smart, snapshot), parsed, token);

        var actual = result.Concepts.Single().Expansions.Where(form => form.Kind == MatchKind.Partial).ToArray();
        if (expands)
        {
            actual.Should().ContainSingle().Which.Should().Be(new QueryExpansion(word, MatchKind.Partial, 0.3));
        }
        else
        {
            actual.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task ExpandAsync_MultiwordTerm_AddsOnePartialExpansionPerEligibleWord()
    {
        var stage = new PartialExpansionStage(new SearchOptions());
        var snapshot = QueryParserTests.Snapshot(new ThesaurusRelation("banking and payment", ["checkout"],
            ThesaurusRelationType.Related, 0.5, ThesaurusDirection.Forward));
        var token = TestContext.Current.CancellationToken;
        var parsed = new QueryParser().Parse(new SearchQuery("banking and payment"), snapshot, token);

        var expanded = await stage.ExpandAsync(new ExpansionContext(Guid.Empty, SearchMode.Smart, snapshot), parsed, token);

        expanded.Concepts.Should().ContainSingle().Which.Expansions.Where(form => form.Kind == MatchKind.Partial)
            .Select(form => form.Term).Should().Equal("banking", "payment");
    }

    [Theory]
    [InlineData("refund", 9, 6)]
    [InlineData("aaaaaa", 3, 2)]
    [InlineData("zyxwvutsrqponmlkjihgfedcba", 12, 8)]
    public void BuildWordQuery_DistinctGrams_SelectsAcrossWordAndRequiresSixtyPercent(string word, int count, int minimum)
    {
        var query = PartialExpansionStage.BuildWordQuery(word)!;
        var clauses = query.Clauses.ToArray();
        var grams = clauses.Select(clause => ((TermQuery)clause.Query).Term).ToArray();
        var allGrams = TextAnalyzer.Analyze(word, SearchFields.Ngram).Select(token => token.Term)
            .Distinct(StringComparer.Ordinal).ToArray();

        clauses.Should().OnlyContain(clause => clause.Occur == Occur.SHOULD);
        grams.Should().HaveCount(count).And.OnlyContain(term => term.Field == SearchFields.Ngram);
        grams.Select(term => term.Text).Should().Equal(Enumerable.Range(0, count)
            .Select(i => allGrams[i * (allGrams.Length - 1) / (count - 1)]));
        query.MinimumNumberShouldMatch.Should().Be(minimum);
    }
}
