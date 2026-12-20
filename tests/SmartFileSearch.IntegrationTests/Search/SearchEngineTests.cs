using AwesomeAssertions;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Fixtures;
using SmartFileSearch.IntegrationTests.Indexing;
using SmartFileSearch.Search.Engine;
using SmartFileSearch.Search.Thesaurus;
using Xunit;

namespace SmartFileSearch.IntegrationTests.Search;

public sealed class SearchEngineTests
{
    [Theory]
    [Trait("AC", "AC-06")]
    [InlineData("Как создать карточку нарушения?", "Создание карточки нарушения", "Создание задачи мониторинга",
        "Карточка запроса", "Нарушение отражается в журнале.", "Создать карточку запроса можно в меню регистрации. После проверки закрывается нарушение.")]
    [InlineData("How to create a violation card?", "Creating a violation card", "Creating a monitoring task",
        "Request card", "The violation is recorded in the log.", "Create the request card from the registration menu. After validation, close the violation.")]
    public async Task SearchAsync_FrequentConceptAndCompetingCardSections_RanksTargetHeadingFirst(
        string query, string target, string monitoring, string requestCard, string ordinaryNote, string requestExample)
    {
        using var fixture = new IndexTestLibrary();
        using var provider = DemoProvider();
        var token = TestContext.Current.CancellationToken;
        string[] headings = [monitoring, requestCard, .. Enumerable.Range(1, 25).Select(number => $"§ {number}"), target];
        string[] bodies = [ordinaryNote, requestExample, .. Enumerable.Repeat(ordinaryNote, 25), ordinaryNote];
        var document = await fixture.OpenTextAsync(string.Join('\n', bodies), token);
        await fixture.PublishAsync(document, WithHeadings(), token);

        var response = await new SearchEngine(fixture.Index, provider).SearchAsync(document.DocumentId,
            new SearchQuery(query, Sensitivity: SearchSensitivity.Medium), token);

        response.Results[0].FragmentIds.Should().Contain(headings.Length - 1, "the heading's concepts must outweigh competing mentions");
        response.Results[0].Explanation.ProximityContribution.Should().BeGreaterThan(0);
        response.Results.Should().Contain(result => result.SectionPath.Headings.Contains(requestCard));

        async IAsyncEnumerable<Fragment> WithHeadings()
        {
            await foreach (var fragment in IndexTestLibrary.Fragments(document.DocumentId, bodies).WithCancellation(token))
            {
                string heading = headings[fragment.FragmentId];
                yield return fragment with { SectionPath = new([heading]), HeadingText = heading };
            }
        }
    }

    [Fact]
    [Trait("AC", "AC-06")]
    public async Task SearchAsync_NaturalQuestionWithDemoDictionary_RanksAnswerInTopThree()
    {
        using var fixture = new IndexTestLibrary();
        using var provider = DemoProvider();
        var token = TestContext.Current.CancellationToken;
        Guid id = await PublishAsync(fixture, token, Ac06Corpus.CreateOriginal());

        var engine = new SearchEngine(fixture.Index, provider);
        var response = await engine.SearchAsync(id,
            new SearchQuery(Ac06Corpus.Question, Sensitivity: SearchSensitivity.Medium), token);

        int rank = Array.FindIndex(response.Results.ToArray(), result => result.Text == Ac06Corpus.Answer) + 1;
        rank.Should().BeInRange(1, 3);
        response.Results[rank - 1].Explanation.ConceptMatches.Should().Contain(
            match => match.Original == "оплата прошла" && match.MatchedForm == "успешном проведении платежа" &&
                match.Kind == MatchKind.Synonym);
    }

    [Theory]
    [InlineData("оплата qzxvjkpw", 1.0, false)]
    [InlineData("оплата qzxvjkpw", 0.0, true)]
    [InlineData("оплата товар", 0.0, false)]
    public async Task SearchAsync_UnmatchedConceptWeight_OnlyDiscountsConceptsAbsentAcrossAllVariants(
        string text, double unmatchedWeight, bool found)
    {
        using var fixture = new IndexTestLibrary();
        using var provider = DemoProvider();
        var token = TestContext.Current.CancellationToken;
        Guid id = await PublishAsync(fixture, token, "Оплата оплата оплата.", "Продукция.");
        var options = new SearchOptions { CandidateCount = 1, Ranking = new() { UnmatchedConceptWeight = unmatchedWeight } };
        var engine = new SearchEngine(fixture.Index, provider, options);

        var response = await engine.SearchAsync(id, new SearchQuery(text, Sensitivity: SearchSensitivity.High), token);

        response.NoRelevantResults.Should().Be(!found);
        if (found)
        {
            var explanation = response.Results.Should().ContainSingle().Which.Explanation;
            explanation.CoverageContribution.Should().Be(options.Ranking.CoverageWeight);
            explanation.ConceptMatches.Should().ContainSingle().Which.Contribution.Should().Be(explanation.CoverageContribution);
        }
    }

    [Fact]
    [Trait("AC", "AC-07")]
    public async Task SearchAsync_PermutedWords_RanksCompleteFragmentFirst()
    {
        using var fixture = new IndexTestLibrary();
        using var provider = DemoProvider();
        var token = TestContext.Current.CancellationToken;
        const string answer = "возврат денежных средств клиенту";
        Guid id = await PublishAsync(fixture, token, "Клиенту поступило уведомление о возврате чека.",
            "Возврат средств оформляется бухгалтерией.", answer, "Средств на счёте недостаточно.");

        var response = await new SearchEngine(fixture.Index, provider)
            .SearchAsync(id, new SearchQuery("клиенту средств возврат"), token);

        response.Results.Should().HaveCountGreaterThan(1);
        response.Results[0].Text.Should().Be(answer);
    }

    [Fact]
    [Trait("AC", "AC-08")]
    [Trait("AC", "AC-09")]
    public async Task SearchAsync_RepeatedConcurrentQueries_PreserveScoresOrderAndSourceOffsets()
    {
        using var fixture = new IndexTestLibrary();
        using var provider = DemoProvider();
        var token = TestContext.Current.CancellationToken;
        const int tiedFragments = 33;
        string[] fragments =
        [
            .. Enumerable.Repeat("🧾 Справка. Оплата товара.", tiedFragments),
            "Поставщик принимает оплату и выдаёт товар.",
            "Контактные данные организации."
        ];
        string extracted = string.Join('\n', fragments);
        Guid id = await PublishAsync(fixture, token, fragments);
        var engine = new SearchEngine(fixture.Index, provider);
        var query = new SearchQuery("оплата товар", MaxResults: 50);
        var baseline = await engine.SearchAsync(id, query, token);
        var repeats = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => engine.SearchAsync(id, query, token)));

        baseline.Results.Select(result => result.FragmentIds.Single()).Should().BeEquivalentTo(Enumerable.Range(0, tiedFragments + 1));
        baseline.Results.Select(result => result.Score).Should().BeInDescendingOrder();
        var ties = baseline.Results.Where(result => result.FragmentIds.Single() < tiedFragments).ToArray();
        ties.Select(result => result.FragmentIds.Single()).Should().Equal(Enumerable.Range(0, tiedFragments));
        ties.Should().OnlyContain(result => result.Score == ties[0].Score);
        baseline.Results.Single(result => result.FragmentIds.Single() == tiedFragments).Score.Should().NotBe(ties[0].Score);
        ties[0].Highlights.Select(range => ties[0].Text[range.Start..range.End])
            .Should().Equal("Оплата", "товара");
        foreach (var response in repeats.Prepend(baseline))
        {
            response.Results.Should().BeEquivalentTo(baseline.Results, options => options.WithStrictOrdering());
            foreach (var result in response.Results)
            {
                int start = checked((int)result.Location.CharStart);
                int end = checked((int)result.Location.CharEnd);
                result.Text.Should().Be(extracted[start..end]);
                string snippet = result.Text[result.SnippetRange.Start..result.SnippetRange.End];
                snippet.Should().NotBeEmpty();
                result.Highlights.Should().NotBeEmpty().And.OnlyContain(range => range.Start < range.End);
            }
        }
    }

    [Fact]
    [Trait("AC", "AC-18")]
    public async Task SearchAsync_NegatedConceptAndInflection_ExplainsWeightedScore()
    {
        using var fixture = new IndexTestLibrary();
        using var provider = DemoProvider();
        var token = TestContext.Current.CancellationToken;
        Guid id = await PublishAsync(fixture, token, "Отсутствие платежа.", "Платежа ожидали.");
        var response = await new SearchEngine(fixture.Index, provider)
            .SearchAsync(id, new SearchQuery("без оплаты"), token);

        response.Results.Should().HaveCount(2);
        var result = response.Results[0];
        result.Text.Should().Be("Отсутствие платежа.");
        var explanation = result.Explanation;
        var match = explanation.ConceptMatches.Should().ContainSingle().Which;
        (match.ConceptIndex, match.Original, match.MatchedForm, match.Kind).Should()
            .Be((0, "оплаты", "платежа", MatchKind.Synonym));
        match.Contribution.Should().BeApproximately(0.28, 1e-12);
        explanation.CoverageContribution.Should().Be(match.Contribution);
        explanation.Bm25Contribution.Should().BeGreaterThan(0);
        explanation.PhraseContribution.Should().Be(0);
        explanation.ProximityContribution.Should().Be(0);
        explanation.HeadingContribution.Should().Be(0);
        explanation.TypoPenalty.Should().Be(0);
        explanation.NegationConsidered.Should().BeTrue();
        explanation.NegationContribution.Should().Be(0.05);
        response.Results[1].Explanation.NegationConsidered.Should().BeTrue();
        response.Results[1].Explanation.NegationContribution.Should().Be(0);
        result.Score.Should().BeApproximately(explanation.Bm25Contribution + explanation.CoverageContribution +
            explanation.NegationContribution, 1e-12);
    }

    [Theory]
    [InlineData("рецепт борща", null)]
    [InlineData("  ", QueryNoticeCode.EmptyQuery)]
    [Trait("AC", "AC-21")]
    public async Task SearchAsync_UnansweredQuery_ReturnsEmptyResultsAndNotices(string query, QueryNoticeCode? notice)
    {
        using var fixture = new IndexTestLibrary();
        using var provider = DemoProvider();
        var token = TestContext.Current.CancellationToken;
        Guid id = await PublishAsync(fixture, token, "Оплата заказа.", "Товар выдан.", "Возврат средств.");

        var response = await new SearchEngine(fixture.Index, provider).SearchAsync(id, new SearchQuery(query), token);

        response.NoRelevantResults.Should().BeTrue();
        response.Results.Should().BeEmpty();
        if (notice is { } code)
        {
            response.Notices.Select(item => item.Code).Should().ContainSingle().Which.Should().Be(code);
            response.Diagnostics.CandidateSelection.Should().Be(TimeSpan.Zero);
        }
    }

    [Theory]
    [InlineData("оплата -эквайринг")]
    [InlineData("оплата NOT эквайринг")]
    [Trait("AC", "AC-22")]
    public async Task SearchAsync_ExplicitExclusion_OmitsLiteralAndInflectedFragments(string query)
    {
        using var fixture = new IndexTestLibrary();
        using var provider = DemoProvider();
        var token = TestContext.Current.CancellationToken;
        Guid id = await PublishAsync(fixture, token, "Оплата наличными.", "Оплата: эквайринг.", "Оплата эквайрингом.");

        var response = await new SearchEngine(fixture.Index, provider).SearchAsync(id, new SearchQuery(query), token);

        response.Results.Should().ContainSingle().Which.Text.Should().Be("Оплата наличными.");
    }

    [Fact]
    [Trait("AC", "AC-22")]
    public async Task SearchAsync_ExcludedPhraseAcrossBoundary_KeepsAdmissibleFragmentsSeparate()
    {
        const string first = "Оплата обработана. Банковской ";
        const string second = "картой проведена оплата покупки.";
        using var fixture = new IndexTestLibrary();
        using var provider = DemoProvider();
        var token = TestContext.Current.CancellationToken;
        var document = await fixture.OpenTextAsync(first + second, token);
        await fixture.PublishAsync(document, Pair(), token);
        var engine = new SearchEngine(fixture.Index, provider);

        var merged = await engine.SearchAsync(document.DocumentId, new SearchQuery("оплата"), token);
        var excluded = await engine.SearchAsync(document.DocumentId,
            new SearchQuery("оплата -\"банковская карта\""), token);

        merged.Results.Should().ContainSingle().Which.Text.Should().Be(first + second);
        excluded.Results.Select(result => result.Text).Should().BeEquivalentTo([first, second]);

        async IAsyncEnumerable<Fragment> Pair()
        {
            await Task.Yield();
            yield return new Fragment(0, document.DocumentId, first, new SectionPath([]), "",
                new SourceLocation(0, first.Length), null, 1, 3);
            yield return new Fragment(1, document.DocumentId, second, new SectionPath([]), "",
                new SourceLocation(first.Length, first.Length + second.Length), 0, null, 4);
        }
    }

    [Fact]
    public async Task SearchAsync_TypoCorrection_PropagatesNoticeAndTimesEachStage()
    {
        using var fixture = new IndexTestLibrary();
        using var provider = DemoProvider();
        var token = TestContext.Current.CancellationToken;
        Guid id = await PublishAsync(fixture, token, "эквайринг", "склад");

        var response = await new SearchEngine(fixture.Index, provider).SearchAsync(id, new SearchQuery("эквайрнг"), token);

        response.Notices.Should().ContainSingle(notice => notice.Code == QueryNoticeCode.TypoCorrected).Which.Args
            .Should().Equal("эквайрнг", "эквайринг");
        var explanation = response.Results.Should().ContainSingle().Which.Explanation;
        explanation.ConceptMatches.Should().ContainSingle().Which.Kind.Should().Be(MatchKind.Typo);
        explanation.TypoPenalty.Should().Be(0.05);
        var diagnostics = response.Diagnostics;
        new[] { diagnostics.Parsing, diagnostics.Expansion, diagnostics.CandidateSelection, diagnostics.Ranking }
            .Should().OnlyContain(duration => duration > TimeSpan.Zero);
        diagnostics.Total.Should().BeGreaterThanOrEqualTo(diagnostics.Parsing + diagnostics.Expansion +
            diagnostics.CandidateSelection + diagnostics.Ranking);
    }

    [Fact]
    [Trait("AC", "AC-28")]
    [Trait("AC", "AC-09")]
    public async Task SearchAsync_RelevantAdjacentFragments_MergesOverlapOnceAndKeepsSourceCoordinates()
    {
        const string first = "Платёж поступил на расчётный счёт. ";
        const string overlap = "Чек. ";
        const string second = "Платёж подтверждён оператором банка.";
        string extracted = first + overlap + second;
        using var fixture = new IndexTestLibrary();
        using var provider = DemoProvider();
        var token = TestContext.Current.CancellationToken;
        var document = await fixture.OpenTextAsync(extracted, token);
        await fixture.PublishAsync(document, Pair(), token);

        var response = await new SearchEngine(fixture.Index, provider)
            .SearchAsync(document.DocumentId, new SearchQuery("платёж", MaxResults: 1), token);

        var result = response.Results.Should().ContainSingle().Which;
        result.Text.Should().Be(extracted);
        result.FragmentIds.Should().Equal(0, 1);
        result.Location.Should().BeEquivalentTo(new SourceLocation(0, extracted.Length, lineStart: 1, lineEnd: 3));
        result.SectionPath.Headings.Should().Equal("Платежи");
        result.Highlights.Should().Equal(new TextRange(0, 6), new TextRange(first.Length + overlap.Length,
            first.Length + overlap.Length + 6));

        async IAsyncEnumerable<Fragment> Pair()
        {
            await Task.Yield();
            yield return new Fragment(0, document.DocumentId, first + overlap, new SectionPath(["Платежи", "Получение"]), "",
                new SourceLocation(0, first.Length + overlap.Length, lineStart: 1, lineEnd: 2), null, 1, 6);
            yield return new Fragment(1, document.DocumentId, overlap + second, new SectionPath(["Платежи", "Подтверждение"]), "",
                new SourceLocation(first.Length, extracted.Length, lineStart: 2, lineEnd: 3), 0, null, 5);
        }
    }

    internal static FileThesaurusProvider DemoProvider() =>
        new(Path.Combine(AppContext.BaseDirectory, "dictionaries", "thesaurus", "demo-payments.json"), []);

    private static async Task<Guid> PublishAsync(IndexTestLibrary fixture, CancellationToken cancellationToken,
        params string[] fragments)
    {
        var document = await fixture.OpenTextAsync(string.Join('\n', fragments), cancellationToken);
        await fixture.PublishAsync(document, IndexTestLibrary.Fragments(document.DocumentId, fragments), cancellationToken);
        return document.DocumentId;
    }
}
