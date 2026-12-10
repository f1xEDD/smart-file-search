using AwesomeAssertions;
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
        var grams = TextAnalyzer.Analyze(word, SearchFields.Ngram).Select(form => form.Term).Distinct(StringComparer.Ordinal)
            .Select(term => new QueryExpansion(term, MatchKind.Partial, 0.3));
        actual.Should().Equal(grams);
        (actual.Length > 0).Should().Be(expands);
    }
}
