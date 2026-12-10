using AwesomeAssertions;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Analysis;
using SmartFileSearch.Search.Query;
using Xunit;

namespace SmartFileSearch.UnitTests.Search.Query;

public sealed class QueryParserTests
{
    [Fact]
    [Trait("AC", "AC-23")]
    public void Parse_QuotedAndUnclosedPhrases_KeepsStopWordsAndReportsUnclosedQuote()
    {
        ParsedQuery result = Parse("возврат \"как есть\" \"не выдан");

        result.Concepts.Select(concept => (concept.Original, concept.Kind, concept.IsNegated)).Should()
            .Equal(("возврат", ConceptKind.Term, false), ("как есть", ConceptKind.Phrase, false),
                ("не выдан", ConceptKind.Phrase, false));
        result.Notices.Should().ContainSingle().Which.Code.Should().Be(QueryNoticeCode.UnknownSyntax);
    }

    [Fact]
    [Trait("AC", "AC-22")]
    public void Parse_ExplicitExclusions_ConsumesOneConceptAndKeepsItsKind()
    {
        ParsedQuery result = Parse("оплата -x NOT that -\"ошибка оплаты\" товар");

        result.Concepts.Select(concept => concept.Original).Should().Equal("оплата", "товар");
        result.Exclusions.Select(concept => (concept.Original, concept.Kind)).Should()
            .Equal(("x", ConceptKind.Term), ("that", ConceptKind.Term), ("ошибка оплаты", ConceptKind.Phrase));
    }

    [Theory]
    [InlineData("оплата -\"\" товар")]
    [InlineData("оплата -\"...\" товар")]
    [InlineData("оплата NOT \"\" товар")]
    [Trait("AC", "AC-22")]
    public void Parse_EmptyExcludedPhrase_DoesNotExcludeNextWord(string text)
    {
        ParsedQuery result = Parse(text);

        result.Concepts.Select(concept => concept.Original).Should().Equal("оплата", "товар");
        result.Exclusions.Should().BeEmpty();
        result.Notices.Should().BeEmpty();
    }

    [Theory]
    [InlineData('-')]
    [InlineData('–')]
    [InlineData('−')]
    [Trait("AC", "AC-22")]
    public void Parse_WordStartingWithMinus_RecognizesAllSupportedMinusCharacters(char minus)
    {
        ParsedQuery result = Parse($"оплата {minus}эквайринг {minus}\"ошибка оплаты\"");

        result.Concepts.Select(concept => concept.Original).Should().Equal("оплата");
        result.Exclusions.Select(concept => concept.Original).Should().Equal("эквайринг", "ошибка оплаты");
    }

    [Fact]
    [Trait("AC", "AC-22")]
    public void Parse_DanglingNot_ReportsUnknownSyntax()
    {
        ParsedQuery result = Parse("оплата NOT");

        result.Exclusions.Should().BeEmpty();
        var notice = result.Notices.Should().ContainSingle().Which;
        notice.Code.Should().Be(QueryNoticeCode.UnknownSyntax);
        notice.Args.Should().Equal("DanglingNot");
    }

    [Theory]
    [InlineData("Что происходит, если оплата прошла, но товар не был выдан?", "оплата", "прошла", "товар", "выдан")]
    [InlineData("What happens if payment goes through and goods are not delivered?", "payment", "goes", "goods", "delivered")]
    [Trait("AC", "AC-06")]
    public void Parse_NaturalQuestionAndNegation_MarksTheNextConcept(
        string text, string first, string second, string third, string negated)
    {
        // The English preposition is a content token with the current stop-word list.
        ParsedQuery result = Parse(text);

        result.Concepts.Where(concept => concept.IsNegated).Select(concept => concept.Original).Should().Equal(negated);
        result.Concepts.Select(concept => concept.Original).Should().Equal(
            first == "payment" ? [first, second, "through", third, negated] : [first, second, third, negated]);
        result.Exclusions.Should().BeEmpty();
    }

    [Fact]
    [Trait("AC", "AC-06")]
    public void Parse_Contraction_MarksOneConceptAndKeepsFollowingConceptPositive()
    {
        ParsedQuery result = Parse("isn't delivered today");

        result.Concepts.Select(concept => (concept.Original, concept.IsNegated)).Should()
            .Equal(("delivered", true), ("today", false));
    }

    [Theory]
    [InlineData("ISO 9001", ConceptKind.Identifier)]
    [InlineData("ГОСТ 34", ConceptKind.Identifier)]
    [InlineData("ERR-1024", ConceptKind.Identifier)]
    [InlineData("3,14", ConceptKind.Identifier)]
    [InlineData("бизнес-процесс", ConceptKind.Term)]
    [Trait("AC", "AC-05")]
    public void Parse_IdentifierAndHyphenatedWord_PreservesSingleAnalyzerConcept(string term, ConceptKind kind)
    {
        ParsedQuery result = Parse(term);

        var concept = result.Concepts.Should().ContainSingle().Which;
        concept.Original.Should().Be(term);
        concept.Kind.Should().Be(kind);
    }

    [Fact]
    [Trait("AC", "AC-06")]
    public void Parse_TwoDictionaryPrefixes_PrefersLongestFullTerm()
    {
        var snapshot = Snapshot(new ThesaurusRelation("карта банка", ["карточка"], ThesaurusRelationType.Synonym,
            0.8, ThesaurusDirection.Forward),
            new ThesaurusRelation("карта банка клиента", ["пластик"], ThesaurusRelationType.Synonym,
                0.8, ThesaurusDirection.Forward));

        ParsedQuery result = Parse("карты банка клиентов возврат", snapshot);

        result.Concepts.Select(concept => concept.Original).Should().Equal("карты банка клиентов", "возврат");
        result.Concepts[0].Kind.Should().Be(ConceptKind.Term);
    }

    [Theory]
    [InlineData("не выдан", "выдан")]
    [InlineData("не был выдан", "выдан")]
    [InlineData("не был выдан клиенту", "выдан клиенту")]
    [Trait("AC", "AC-06")]
    public void Parse_NegationParticleWithDictionaryTerm_MarksTheLongestContentTerm(string phrase, string expected)
    {
        var snapshot = Snapshot(
            new("не выдан", ["невыдача"], ThesaurusRelationType.Related, 0.5, ThesaurusDirection.Forward),
            new("не был выдан", ["отсутствие выдачи"], ThesaurusRelationType.Related, 0.5, ThesaurusDirection.Forward),
            new("не был выдан клиенту", ["ошибка доставки"], ThesaurusRelationType.Related, 0.5, ThesaurusDirection.Forward),
            new("выдан клиенту", ["выдача"], ThesaurusRelationType.Related, 0.5, ThesaurusDirection.Forward));

        ParsedQuery result = Parse($"{phrase} товар", snapshot);

        result.Concepts.Select(concept => (concept.Original, concept.IsNegated)).Should()
            .Equal((expected, true), ("товар", false));
    }

    [Theory]
    [InlineData("Что будет, если возврат не являлся ответом?", "возврат", "ответом")]
    [InlineData("What would happen if payment would not be refunded?", "payment", "refunded")]
    [InlineData("Когда произошёл возврат, почему не случилось зачисление?", "возврат", "зачисление")]
    public void Parse_InflectedQueryStopWords_SkipsThemBeforeAndAfterNegation(string query, string first, string second)
    {
        var result = Parse(query);

        result.Concepts.Select(concept => (concept.Original, concept.IsNegated)).Should()
            .Equal((first, false), (second, true));
    }

    [Theory]
    [InlineData("", QueryNoticeCode.EmptyQuery)]
    [InlineData("  ... ", QueryNoticeCode.EmptyQuery)]
    [InlineData("что как если происходит how what when", QueryNoticeCode.StopWordsOnly)]
    [InlineData("NOT оплата -x", QueryNoticeCode.EmptyQuery)]
    [Trait("AC", "AC-22")]
    public void Parse_EmptyStopWordsOrExclusions_ReportsNoPositiveConcept(string text, QueryNoticeCode notice)
    {
        ParsedQuery result = Parse(text);

        result.Concepts.Should().BeEmpty();
        result.Notices.Should().ContainSingle().Which.Code.Should().Be(notice);
    }

    [Fact]
    public void Parse_ConceptLimit_RetainsInputOrderAndReportsTruncation()
    {
        var parser = new QueryParser(new SearchOptions { MaxConcepts = 2 });
        ParsedQuery result = parser.Parse(new SearchQuery("alpha -beta gamma"), Snapshot(),
            TestContext.Current.CancellationToken);

        result.Concepts.Select(concept => concept.Original).Should().Equal("alpha");
        result.Exclusions.Select(concept => concept.Original).Should().Equal("beta");
        result.Notices.Should().ContainSingle().Which.Code.Should().Be(QueryNoticeCode.Truncated);
    }

    [Fact]
    public void Parse_ConceptOptionExceedsHardLimit_StopsAtSixtyFourIncludingExclusions()
    {
        string text = string.Join(' ', Enumerable.Repeat("alpha -beta", 33));
        var parser = new QueryParser(new SearchOptions { MaxConcepts = 100 });

        ParsedQuery result = parser.Parse(new SearchQuery(text), Snapshot(), TestContext.Current.CancellationToken);

        result.Concepts.Should().HaveCount(32);
        result.Exclusions.Should().HaveCount(32);
        result.Notices.Should().ContainSingle().Which.Code.Should().Be(QueryNoticeCode.Truncated);
    }

    [Fact]
    public void Parse_FiveThousandTokenPhrase_TruncatesPhraseAndKeepsFollowingWord()
    {
        string phrase = string.Join(' ', Enumerable.Range(1, 5000).Select(i => FormattableString.Invariant($"x{i}")));

        ParsedQuery result = Parse($"\"{phrase}\" last");

        result.Concepts.Select(concept => concept.Kind).Should().Equal(ConceptKind.Phrase, ConceptKind.Term);
        TextAnalyzer.Analyze(result.Concepts[0].Original, SearchFields.Exact).Select(token => token.Term).Should()
            .Equal(Enumerable.Range(1, 32).Select(i => FormattableString.Invariant($"x{i}")));
        result.Concepts[1].Original.Should().Be("last");
        var notice = result.Notices.Should().ContainSingle().Which;
        notice.Code.Should().Be(QueryNoticeCode.Truncated);
        notice.Args.Should().Equal("32");
    }

    [Theory]
    [InlineData(255, true)]
    [InlineData(256, false)]
    public void Parse_StopWordsAtTokenLimit_CountsRawPositionsAndTruncatesOnlyOverflow(int stopWords, bool keepsLast)
    {
        string text = string.Join(' ', Enumerable.Repeat("как", stopWords).Append("оплата"));

        ParsedQuery result = Parse(text);

        if (keepsLast)
        {
            result.Concepts.Should().ContainSingle().Which.Original.Should().Be("оплата");
            result.Notices.Should().BeEmpty();
        }
        else
        {
            result.Concepts.Should().BeEmpty();
            result.Notices.Select(n => n.Code).Should().Equal(QueryNoticeCode.Truncated, QueryNoticeCode.StopWordsOnly);
        }
    }

    [Fact]
    public void Parse_PhraseCrossesTotalTokenLimit_KeepsOnlyRemainingPositions()
    {
        string text = string.Join(' ', Enumerable.Repeat("как", 255).Append("\"first second\" last"));

        ParsedQuery result = Parse(text);

        var concept = result.Concepts.Should().ContainSingle().Which;
        concept.Kind.Should().Be(ConceptKind.Phrase);
        concept.Original.Should().Be("first");
        var notice = result.Notices.Should().ContainSingle().Which;
        notice.Code.Should().Be(QueryNoticeCode.Truncated);
        notice.Args.Should().Equal("256");
    }

    private static ParsedQuery Parse(string text, ThesaurusSnapshot? snapshot = null) =>
        new QueryParser().Parse(new SearchQuery(text), snapshot ?? Snapshot(), TestContext.Current.CancellationToken);

    internal static ThesaurusSnapshot Snapshot(params ThesaurusRelation[] relations) =>
        new([new ThesaurusSource(1, "test", null, null, true, [.. relations], [])], [], new NegationMarkers(null, []));
}
