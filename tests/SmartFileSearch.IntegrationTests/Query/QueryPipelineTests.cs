using AwesomeAssertions;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.IntegrationTests.Indexing;
using SmartFileSearch.Search.Query;
using SmartFileSearch.Search.Thesaurus;
using Xunit;

namespace SmartFileSearch.IntegrationTests.Query;

public sealed class QueryPipelineTests
{
    private const string NaturalQuestion = "Что происходит, если оплата прошла, но товар не был выдан?";
    private const string NaturalAnswer =
        "При успешном проведении платежа и отсутствии фактической выдачи продукции инициируется возврат денежных средств";

    [Theory]
    [InlineData("гидравлическая станция", "ГСТ", "ГСТ", 0.8)]
    [InlineData("гидравлические станции", "ГСТ", "ГСТ", 0.8)]
    [InlineData("ГСТ", "гидравлическая станция", "гидравлическая станция", 0.9)]
    [Trait("AC", "AC-24")]
    public async Task SelectCandidatesAsync_AbbreviationAndFullName_MatchBothDirectionsInSmartOnly(
        string text, string passage, string target, double weight)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, passage);
        var snapshot = Snapshot(new ThesaurusRelation("ГСТ", ["гидравлическая станция"],
            ThesaurusRelationType.Abbreviation, 0.9, ThesaurusDirection.Forward));
        var pipeline = new QueryPipeline(fixture.Index);

        var smart = await pipeline.SelectCandidatesAsync(id, new SearchQuery(text), snapshot, token);
        var exact = await pipeline.SelectCandidatesAsync(id, new SearchQuery(text, SearchMode.Exact), snapshot, token);

        smart.Candidates.Candidates.Should().ContainSingle().Which.Fragment.Text.Should().Be(passage);
        smart.Query.Concepts.Should().ContainSingle().Which.Expansions
            .Should().Contain(new QueryExpansion(target, MatchKind.Abbreviation, weight, "test"));
        exact.Candidates.Candidates.Should().BeEmpty();
        exact.Query.Concepts.Select(concept => concept.Original).Should().Equal(text.Split(' '));
        exact.Query.Concepts.SelectMany(concept => concept.Expansions).Should()
            .NotContain(form => form.Kind == MatchKind.Abbreviation);
    }

    [Fact]
    [Trait("AC", "AC-05")]
    public async Task SelectCandidatesAsync_TypoCorrection_TranslatesOnlySelectedCorrectionWithoutCorrectingOutputs()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, "терминал", "терминал", "термнол", "terminal", "valve", "sensor");
        var snapshot = Snapshot(
            new("терминал", ["terminal", "valvve"], ThesaurusRelationType.Translation, 0.75, ThesaurusDirection.Forward),
            new("термнол", ["sensor"], ThesaurusRelationType.Translation, 0.75, ThesaurusDirection.Forward));
        var options = new SearchOptions();
        options.Typo.MaxCandidates = 1;

        var result = await new QueryPipeline(fixture.Index, options).SelectCandidatesAsync(id, new SearchQuery("термнал"),
            snapshot, token);

        var forms = result.Query.Concepts.Should().ContainSingle().Which.Expansions;
        forms.Where(form => form.Kind == MatchKind.Typo).Select(form => form.Term).Should().Equal("терминал");
        forms.Where(form => form.Kind == MatchKind.Translation).Select(form => form.Term).Should().Equal("terminal", "valvve");
        result.Candidates.Candidates.Select(candidate => candidate.Fragment.Text).Should().Contain("terminal")
            .And.NotContain("sensor").And.NotContain("valve");
    }

    [Theory]
    [InlineData("платёж", MatchKind.Morphological)]
    [InlineData("платежами", MatchKind.Morphological)]
    [InlineData("payments", MatchKind.Translation)]
    [Trait("AC", "AC-04")]
    public async Task SelectCandidatesAsync_InflectionsAndDirectTranslation_FindPaymentFragment(string text, MatchKind kind)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, "Срок платежа истёк.", "Архив документов.");
        using var provider = DemoProvider();
        var snapshot = await provider.GetSnapshotAsync(token);
        snapshot.Diagnostics.Should().BeEmpty();

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(id, new SearchQuery(text), snapshot, token);

        result.Candidates.Candidates.Should().ContainSingle().Which.Fragment.FragmentId.Should().Be(0);
        result.Query.Concepts.Single().Expansions.Should().Contain(form => form.Kind == kind);
    }

    [Fact]
    [Trait("AC", "AC-05")]
    public async Task SelectCandidatesAsync_AbsentMisspelling_FindsCorrectionAndReportsIt()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, "эквайринг", "возмещение");

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(id,
            new SearchQuery("эквайрнг"), EmptySnapshot(), token);

        result.Query.Concepts.Single().Expansions.Should().Contain(new QueryExpansion("эквайринг", MatchKind.Typo, 0.6));
        var notice = result.Query.Notices.Should().ContainSingle().Which;
        notice.Code.Should().Be(QueryNoticeCode.TypoCorrected);
        notice.Args.Should().Equal("эквайрнг", "эквайринг");
        var hit = result.Candidates.Candidates.Should().ContainSingle().Which;
        hit.Fragment.Text.Should().Be("эквайринг");
        hit.Bm25Score.Should().BeGreaterThan(0);
    }

    [Theory]
    [InlineData("эквайринг", "эквайринг", "эквайрнг")]
    [InlineData("payments", "payment", "paymenxs")]
    [InlineData("boks", "books", "book")]
    [InlineData("ERR-1024", "ERR-1023", "ERR-1022")]
    [InlineData("12345", "12346", "12347")]
    [InlineData("\"эквайрнг\"", "эквайринг", "эквайрнга")]
    [InlineData("ISO 9001", "ISO 9000", "ISO 9002")]
    [Trait("AC", "AC-05")]
    public async Task SelectCandidatesAsync_IneligibleInput_DoesNotGenerateTypoExpansions(
        string text, string first, string second)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, first, second);

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(id,
            new SearchQuery(text), EmptySnapshot(), token);

        result.Query.Concepts.Single().Expansions.Should().NotContain(form => form.Kind == MatchKind.Typo);
        result.Query.Notices.Should().BeEmpty();
    }

    [Theory]
    [InlineData("qlmnopqz", "almnopqz", "blmnopqz", "clmnopqz", "dlmnopqz", "ejmnopqz")]
    [InlineData("qlmnop", "almnop", "blmnop", "clmnop", "dlmnox", "ejmnop")]
    [Trait("AC", "AC-05")]
    public async Task SelectCandidatesAsync_TypoCandidates_HonorsEditDistanceFrequencyOrdinalAndCount(
        string text, string a, string b, string c, string d, string e)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, a, b, b, c, c, d, e, e, e, e);

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(id, new SearchQuery(text),
            EmptySnapshot(), token);

        result.Query.Concepts.Single().Expansions.Where(form => form.Kind == MatchKind.Typo)
            .Select(form => form.Term).Should().Equal(a, b, c);
    }

    [Fact]
    [Trait("AC", "AC-05")]
    public async Task SelectCandidatesAsync_LongMisspellingTwoEditsAway_RetainsCorrection()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, "ejmnopqz");

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(id, new SearchQuery("qlmnopqz"),
            EmptySnapshot(), token);

        result.Query.Concepts.Single().Expansions.Should().Contain(new QueryExpansion("ejmnopqz", MatchKind.Typo, 0.6));
    }

    [Fact]
    [Trait("AC", "AC-06")]
    public async Task SelectCandidatesAsync_NaturalQuestionWithDemoDictionary_ReturnsAnswerAndRankingInputs()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        using var provider = DemoProvider();
        var snapshot = await provider.GetSnapshotAsync(token);
        snapshot.Diagnostics.Should().BeEmpty();
        Guid id = await PublishAsync(fixture, token, NaturalAnswer, "Описание аппарата", "Оплата и товар");

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(id,
            new SearchQuery(NaturalQuestion), snapshot, token);

        result.Query.Concepts.Select(concept => (concept.Original, concept.IsNegated)).Should()
            .Equal(("оплата прошла", false), ("товар", false), ("выдан", true));
        result.Query.Concepts[0].Expansions.Should().Contain(form =>
            form.Term == "успешное проведение платежа" && form.Kind == MatchKind.Synonym);
        result.Query.Concepts[1].Expansions.Should().Contain(form => form.Term == "продукция" && form.Kind == MatchKind.Synonym);
        result.Query.Concepts[2].Expansions.Should().Contain(form =>
            form.Term == "невыдача" && form.Kind == MatchKind.Related);
        result.NegationMarkers.Markers.Should().Contain("отсутствие");
        result.Candidates.ConceptIdfWeights.Should().HaveCount(3).And.OnlyContain(weight => weight > 0);
        result.Candidates.Candidates.Should().Contain(hit => hit.Fragment.Text == NaturalAnswer);
    }

    [Fact]
    [Trait("AC", "AC-07")]
    public async Task SelectCandidatesAsync_PermutedWords_FindsFragment()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, "возврат денежных средств клиенту", "склад");

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(id,
            new SearchQuery("клиенту средств возврат"), EmptySnapshot(), token);

        result.Candidates.Candidates.Should().ContainSingle().Which.Fragment.FragmentId.Should().Be(0);
    }

    [Theory]
    [InlineData("оплата -эквайринг")]
    [InlineData("оплата NOT эквайринг")]
    [Trait("AC", "AC-22")]
    public async Task SelectCandidatesAsync_ExplicitExclusion_RemovesLiteralAndInflectedForms(string text)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, "оплата", "оплата эквайринг", "оплата эквайрингом");

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(id,
            new SearchQuery(text), EmptySnapshot(), token);

        var excluded = result.Query.Exclusions.Should().ContainSingle().Which;
        excluded.Expansions.Should().Contain(form => form.Kind == MatchKind.Morphological);
        result.Candidates.Candidates.Should().ContainSingle().Which.Fragment.FragmentId.Should().Be(0);
    }

    [Fact]
    [Trait("AC", "AC-22")]
    public async Task SelectCandidatesAsync_OnlyExclusions_ReportsEmptyWithoutLookingUpDocument()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(Guid.NewGuid(),
            new SearchQuery("-эквайринг"), EmptySnapshot(), token);

        result.Candidates.Candidates.Should().BeEmpty();
        result.Query.Notices.Should().ContainSingle().Which.Code.Should().Be(QueryNoticeCode.EmptyQuery);
    }

    [Theory]
    [InlineData("оплата", "платежа")]
    [InlineData("эквайрнг", "эквайринг")]
    [Trait("AC", "AC-23")]
    public async Task SelectCandidatesAsync_ExactMode_RejectsSynonymsTyposAndPartialMatches(string text, string fragment)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        using var provider = DemoProvider();
        var snapshot = await provider.GetSnapshotAsync(token);
        Guid id = await PublishAsync(fixture, token, fragment);

        var pipeline = new QueryPipeline(fixture.Index);
        var exact = await pipeline.SelectCandidatesAsync(id, new SearchQuery(text, SearchMode.Exact), snapshot, token);
        var smart = await pipeline.SelectCandidatesAsync(id, new SearchQuery(text), snapshot, token);

        exact.Candidates.Candidates.Should().BeEmpty();
        exact.Query.Concepts.Single().Expansions.Should().OnlyContain(form =>
            form.Kind == MatchKind.Exact || form.Kind == MatchKind.Morphological);
        exact.Query.Notices.Should().BeEmpty();
        smart.Candidates.Candidates.Should().ContainSingle();
    }

    [Fact]
    [Trait("AC", "AC-23")]
    public async Task SelectCandidatesAsync_ExactMode_RequiresEveryConceptAndLiteralAdjacentPhrase()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, "возврат денежных средств клиенту", "возврат денежных средств",
            "возврат средств денежных клиенту", "возврат денежными средствами клиенту", "возврат денежных иных средств клиенту");

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(id,
            new SearchQuery("\"денежных средств\" клиенты", SearchMode.Exact), EmptySnapshot(), token);

        result.Candidates.Candidates.Should().ContainSingle().Which.Fragment.FragmentId.Should().Be(0);
    }

    [Fact]
    [Trait("AC", "AC-23")]
    public async Task SelectCandidatesAsync_MultiwordDemoTerm_ExactIgnoresDictionaryAndSmartMatchesAllWords()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        using var provider = DemoProvider();
        var snapshot = await provider.GetSnapshotAsync(token);
        Guid id = await PublishAsync(fixture, token, "карта банковская", "банковская кредитная карта",
            "банковская карта", "карта и банковская", "карта клиента", "bank card");
        var pipeline = new QueryPipeline(fixture.Index);
        var query = new SearchQuery("банковская карта", SearchMode.Exact);

        var exact = await pipeline.SelectCandidatesAsync(id, query, snapshot, token);
        var exactWithoutDictionary = await pipeline.SelectCandidatesAsync(id, query, EmptySnapshot(), token);
        var smartWithoutPartial = await new QueryPipeline(fixture.Index, new SearchOptions { PartialWeight = 0 })
            .SelectCandidatesAsync(id, query with { Mode = SearchMode.Smart }, snapshot, token);

        exact.Query.Concepts.Select(concept => concept.Original).Should().Equal("банковская", "карта");
        exact.Candidates.Candidates.Select(hit => hit.Fragment.FragmentId).Should().BeEquivalentTo([0, 1, 2, 3]);
        exact.Candidates.Candidates.Select(hit => (hit.Fragment.FragmentId, hit.Bm25Score)).Should()
            .Equal(exactWithoutDictionary.Candidates.Candidates.Select(hit => (hit.Fragment.FragmentId, hit.Bm25Score)));
        smartWithoutPartial.Query.Concepts.Should().ContainSingle().Which.Original.Should().Be("банковская карта");
        smartWithoutPartial.Candidates.Candidates.Should().Contain(hit => hit.Fragment.FragmentId == 1 && hit.Bm25Score > 0);
        smartWithoutPartial.Candidates.Candidates.Should().NotContain(hit => hit.Fragment.FragmentId == 4);
    }

    [Fact]
    [Trait("AC", "AC-24")]
    public async Task SelectCandidatesAsync_EightMaximumWeightRelatedLinks_RetainsExactAndMorphology()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, "оплатой", "архив");
        var source = new ThesaurusSource(1, "test", null, null, true,
            [new("оплата", ["a1", "a2", "a3", "a4", "a5", "a6", "a7", "a8"],
                ThesaurusRelationType.Related, 1.0, ThesaurusDirection.Forward)], []);
        var snapshot = new ThesaurusSnapshot([source], [], new NegationMarkers(null, []));

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(id, new SearchQuery("оплата"),
            snapshot, token);

        var forms = result.Query.Concepts.Should().ContainSingle().Which.Expansions;
        forms.Should().HaveCount(8).And.Contain(form => form.Kind == MatchKind.Exact)
            .And.Contain(form => form.Kind == MatchKind.Morphological);
        result.Candidates.Candidates.Should().ContainSingle().Which.Fragment.Text.Should().Be("оплатой");
    }

    [Fact]
    public async Task SelectCandidatesAsync_OneSharedNgram_RequiresEnoughNgramsToMatch()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, "abcxxz", "abcdefghijklmnqqqq", "qqq");

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(id,
            new SearchQuery("abcdefghijklmnop"), EmptySnapshot(), token);

        result.Query.Concepts.Single().Expansions.Should().ContainSingle(form => form.Kind == MatchKind.Partial);
        result.Candidates.Candidates.Should().ContainSingle().Which.Fragment.FragmentId.Should().Be(1);
    }

    [Theory]
    [InlineData(SearchMode.Smart)]
    [InlineData(SearchMode.Exact)]
    [Trait("AC", "AC-05")]
    public async Task SelectCandidatesAsync_SpacedIdentifier_MatchesOnlyAdjacentLiteralTokens(SearchMode mode)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, "стандарт ISO 9001", "ISO стандарт 9001", "ISO 9002", "9001 ISO");

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(id,
            new SearchQuery("ISO 9001", mode), EmptySnapshot(), token);

        result.Query.Concepts.Should().ContainSingle().Which.Kind.Should().Be(ConceptKind.Identifier);
        result.Candidates.Candidates.Should().ContainSingle().Which.Fragment.FragmentId.Should().Be(0);
    }

    [Fact]
    public async Task SelectCandidatesAsync_CustomCandidateCount_UsesConfiguredLimitAndReturnsBm25Scores()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, "возврат", "возврат денежных средств", "возврат товара");
        var pipeline = new QueryPipeline(fixture.Index, new SearchOptions { CandidateCount = 2 });

        var result = await pipeline.SelectCandidatesAsync(id, new SearchQuery("возврат"), EmptySnapshot(), token);

        result.Candidates.Candidates.Should().HaveCount(2).And.OnlyContain(hit => hit.Bm25Score > 0);
        result.Candidates.Candidates.Select(hit => hit.Bm25Score).Should().BeInDescendingOrder();
    }

    [Theory]
    [InlineData(SearchMode.Smart, 1)]
    [InlineData(SearchMode.Exact, 0)]
    [Trait("AC", "AC-23")]
    public async Task SelectCandidatesAsync_StopWordsOnly_ReportsNoticeAndUsesModeSpecificFallback(SearchMode mode, int count)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, "как оформить возврат");

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(id,
            new SearchQuery("как", mode), EmptySnapshot(), token);

        result.Query.Notices.Should().ContainSingle().Which.Code.Should().Be(QueryNoticeCode.StopWordsOnly);
        result.Candidates.Candidates.Should().HaveCount(count);
    }

    [Fact]
    public async Task SelectCandidatesAsync_StopWordFallbackWithUnclosedQuote_DeduplicatesNoticeByCodeAndArgs()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        Guid id = await PublishAsync(fixture, token, "как оформить возврат");

        var result = await new QueryPipeline(fixture.Index).SelectCandidatesAsync(id,
            new SearchQuery("как \""), EmptySnapshot(), token);

        result.Query.Notices.Select(notice => notice.Code).Should()
            .Equal(QueryNoticeCode.UnknownSyntax, QueryNoticeCode.StopWordsOnly);
        result.Query.Notices[0].Args.Should().Equal("UnclosedQuote");
        result.Candidates.Candidates.Should().ContainSingle();
    }

    private static ThesaurusSnapshot EmptySnapshot() => new([], [], new NegationMarkers(null, []));

    private static ThesaurusSnapshot Snapshot(params ThesaurusRelation[] relations) =>
        new([new ThesaurusSource(1, "test", null, null, true, [.. relations], [])], [], new NegationMarkers(null, []));

    internal static FileThesaurusProvider DemoProvider() =>
        new(Path.Combine(AppContext.BaseDirectory, "dictionaries", "thesaurus", "demo-payments.json"), []);

    private static async Task<Guid> PublishAsync(IndexTestLibrary fixture, CancellationToken cancellationToken,
        params string[] texts)
    {
        var record = await fixture.OpenTextAsync("original", cancellationToken);
        await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, texts), cancellationToken);
        return record.DocumentId;
    }
}
