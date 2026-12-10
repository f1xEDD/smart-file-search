using AwesomeAssertions;
using SmartFileSearch.Search.Analysis;
using Xunit;

namespace SmartFileSearch.UnitTests.Search.Analysis;

public sealed class TextAnalyzerTests
{
    [Fact]
    [Trait("AC", "AC-04")]
    public void Analyze_RussianPaymentInflections_ShareAMorphologicalTerm()
    {
        string[] forms = ["платёж", "платежа", "платежами", "платежей"];
        IEnumerable<string> common = Terms(forms[0]);
        foreach (string form in forms.Skip(1))
        {
            common = common.Intersect(Terms(form), StringComparer.Ordinal);
        }

        common.Should().Contain("платеж");
        TextAnalyzer.Analyze("платёж", SearchFields.Exact)
            .Should().Equal(TextAnalyzer.Analyze("платеж", SearchFields.Exact));
    }

    [Fact]
    [Trait("AC", "AC-04")]
    [Trait("AC", "AC-16")]
    public void Analyze_EnglishPaymentInflections_ShareTermsAndKeepAllLemmasAtOnePosition()
    {
        TextAnalyzer.Analyze("payment payments", SearchFields.Lemma).Should().Equal(
            new AnalyzedToken("pay", 0, 0, 7, TokenLanguage.English),
            new AnalyzedToken("payment", 0, 0, 7, TokenLanguage.English),
            new AnalyzedToken("payment", 1, 8, 16, TokenLanguage.English));
        TextAnalyzer.Analyze("payment payments", SearchFields.Stem)
            .Select(token => token.Term).Should().Equal("payment", "payment");
    }

    [Fact]
    [Trait("AC", "AC-04")]
    public void Analyze_VydanAndVydacha_ProduceDistinctLemmasAndStems()
    {
        TextAnalyzer.Analyze("выдан выдача", SearchFields.Lemma)
            .Select(token => token.Term).Should().Equal("выданный", "выдача");
        TextAnalyzer.Analyze("выдан выдача", SearchFields.Stem)
            .Select(token => token.Term).Should().Equal("выда", "выдач");
    }

    [Fact]
    [Trait("AC", "AC-16")]
    public void Analyze_UnknownWords_FallBackToSnowballButKeepKnownUnchangedLemmas()
    {
        const string text = "zzzzpayments абырвалгами happily";
        TextAnalyzer.Analyze(text, SearchFields.Lemma).Should().Equal(
            new AnalyzedToken("zzzzpayment", 0, 0, 12, TokenLanguage.English),
            new AnalyzedToken("абырвалг", 1, 13, 24, TokenLanguage.Russian),
            new AnalyzedToken("happily", 2, 25, 32, TokenLanguage.English));
        TextAnalyzer.Analyze(text, SearchFields.Stem).Select(token => token.Term)
            .Should().Equal("zzzzpayment", "абырвалг", "happili");
    }

    [Theory]
    [InlineData("ERR-1024", "err-1024", "ERR|1024")]
    [InlineData("e-mail", "e-mail", "e|mail")]
    [InlineData("v2.3.1", "v2.3.1", "v2|3|1")]
    [InlineData("192.168.0.1", "192.168.0.1", "192|168|0|1")]
    [InlineData("A-12/3", "a-12/3", "A|12|3")]
    [Trait("AC", "AC-16")]
    public void Analyze_CompactIdentifier_EmitsWholeAndPartsWithOriginalOffsets(
        string identifier, string whole, string parts)
    {
        string text = $"({identifier}), 42!";
        var tokens = TextAnalyzer.Analyze(text, SearchFields.Exact);
        string[] surfaces = parts.Split('|');
        tokens.Select(token => token.Term).Should().Equal(
            new[] { whole }.Concat(surfaces.Select(surface => surface.ToLowerInvariant())).Append("42"));
        tokens.Select(token => text[token.StartOffset..token.EndOffset]).Should()
            .Equal(new[] { identifier }.Concat(surfaces).Append("42"));
        tokens.Take(tokens.Count - 1).Should().OnlyContain(token => token.Position == 0);
        tokens[^1].Position.Should().Be(1);
    }

    [Fact]
    [Trait("AC", "AC-16")]
    public void Analyze_SpacedIdentifiersAndMixedWords_PreservesAdjacentPositions()
    {
        TextAnalyzer.Analyze("ISO 9001; ГОСТ 34: X100 руEN abc.def", SearchFields.Exact).Should().Equal(
            new AnalyzedToken("iso", 0, 0, 3, TokenLanguage.English),
            new AnalyzedToken("9001", 1, 4, 8, TokenLanguage.None),
            new AnalyzedToken("гост", 2, 10, 14, TokenLanguage.Russian),
            new AnalyzedToken("34", 3, 15, 17, TokenLanguage.None),
            new AnalyzedToken("x100", 4, 19, 23, TokenLanguage.None),
            new AnalyzedToken("руen", 5, 24, 28, TokenLanguage.None),
            new AnalyzedToken("abc", 6, 29, 32, TokenLanguage.English),
            new AnalyzedToken("def", 7, 33, 36, TokenLanguage.English));
    }

    [Theory]
    [InlineData(SearchFields.Exact)]
    [InlineData(SearchFields.Stem)]
    [InlineData(SearchFields.Lemma)]
    [InlineData(SearchFields.Ngram)]
    [InlineData(SearchFields.Heading)]
    [InlineData(SearchFields.HeadingLemma)]
    [Trait("AC", "AC-16")]
    public void Analyze_MixedUnicodeText_EveryFieldKeepsOriginalSurfaceSpans(string field)
    {
        const string text = "😀 ПЛАТЁЖ ofﬁce Ａ-１２/３ co\u00adoperate cafe\u0301 Ⓐ 𐐀 плате-\nжа";
        string[][] expectedSurfaces =
        [
            ["ПЛАТЁЖ"], ["ofﬁce"], ["Ａ-１２/３", "Ａ", "１２", "３"], ["co\u00adoperate"],
            ["cafe\u0301"], ["Ⓐ"], ["𐐀"], ["плате"], ["жа"]
        ];
        var groups = TextAnalyzer.Analyze(text, field).GroupBy(token => token.Position).ToArray();
        int[] expectedPositions = field == SearchFields.Ngram ? [0, 1, 2, 3] : [0, 1, 2, 3, 4, 5, 6, 7, 8];
        groups.Select(group => group.Key).Should().Equal(expectedPositions);
        foreach (var group in groups)
        {
            string[] surfaces = group.Select(token => text[token.StartOffset..token.EndOffset])
                .Distinct(StringComparer.Ordinal).ToArray();
            string[] expected = field == SearchFields.Ngram ? [expectedSurfaces[group.Key][0]] : expectedSurfaces[group.Key];
            surfaces.Should().Equal(expected);
        }
    }

    [Fact]
    [Trait("AC", "AC-16")]
    public void Analyze_CompatibilityAndSoftHyphens_FoldsTermsWithoutJoiningLines()
    {
        const string text = "\0Ⓐ ofﬁce Ａ－１２ co\u00adoperate e-\u00admail cafe\u0301 плате-\r\nжа";
        TextAnalyzer.Analyze(text, SearchFields.Exact).Select(token => token.Term)
            .Should().Equal("a", "office", "a-12", "a", "12", "cooperate", "e-mail", "e", "mail", "café", "плате", "жа");
    }

    [Theory]
    [InlineData(SearchFields.Stem)]
    [InlineData(SearchFields.Lemma)]
    [Trait("AC", "AC-16")]
    public void Analyze_MixedScriptDigitsAndOtherScripts_DoesNotStemThem(string field)
    {
        const string text = "paymentЫ товар2 1234 ελληνικά";
        var exact = TextAnalyzer.Analyze(text, SearchFields.Exact);
        exact.Should().OnlyContain(token => token.Language == TokenLanguage.None);
        TextAnalyzer.Analyze(text, field).Should().Equal(exact);
    }

    [Fact]
    [Trait("AC", "AC-16")]
    public void Analyze_HeadingFields_MatchTheirBodyFields()
    {
        const string text = "Платёж payments ERR-1024";
        TextAnalyzer.Analyze(text, SearchFields.Heading)
            .Should().Equal(TextAnalyzer.Analyze(text, SearchFields.Exact));
        TextAnalyzer.Analyze(text, SearchFields.HeadingLemma)
            .Should().Equal(TextAnalyzer.Analyze(text, SearchFields.Lemma));
    }

    [Fact]
    [Trait("AC", "AC-16")]
    public void Analyze_FiveAndSixCodePointTokens_OnlyEmitsThreeToFiveGramsFromSixCodePoints()
    {
        var tokens = TextAnalyzer.Analyze("𐐀abcd abcdef", SearchFields.Ngram);
        tokens.Select(token => token.Term)
            .Should().Equal("abc", "abcd", "abcde", "bcd", "bcde", "bcdef", "cde", "cdef", "def");
        tokens.Should().OnlyContain(token =>
            token.Position == 1 && token.StartOffset == 7 && token.EndOffset == 13 &&
            token.Language == TokenLanguage.English);
    }

    [Fact]
    [Trait("AC", "AC-16")]
    public void IsStopWord_QueryQuestionWordsAndNegations_RemovesOnlyQuestionWords()
    {
        const string text = "Что как если происходит ли не ни без What how if happens does not no without";
        var indexed = TextAnalyzer.Analyze(text, SearchFields.Exact);
        indexed.Select(token => token.Term)
            .Should().Equal("что", "как", "если", "происходит", "ли", "не", "ни", "без",
                "what", "how", "if", "happens", "does", "not", "no", "without");
        indexed.Where(token => !StopWords.IsStopWord(token.Term, token.Language)).Select(token => token.Term)
            .Should().Equal("не", "ни", "без", "not", "no", "without");
        StopWords.IsStopWord("what", TokenLanguage.None).Should().BeFalse();
        StopWords.IsStopWord("what", TokenLanguage.Russian).Should().BeFalse();
    }

    [Fact]
    [Trait("AC", "AC-16")]
    public async Task Analyze_EightConcurrentThreads_ReturnsIdenticalTokens()
    {
        string text = string.Concat(Enumerable.Repeat("Что происходит? Платёж, payment payments, ERR-1024. ", 40));
        using var start = new Barrier(8);
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        var workers = new Task<IReadOnlyList<AnalyzedToken>>[8];
        for (int i = 0; i < workers.Length; i++)
        {
            workers[i] = Task.Factory.StartNew(() =>
            {
                start.SignalAndWait(cancellation);
                return TextAnalyzer.Analyze(text, SearchFields.Lemma);
            }, cancellation, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        var results = await Task.WhenAll(workers);
        var expected = TextAnalyzer.Analyze(text, SearchFields.Lemma);
        expected.Should().Contain(token => token.Term == "payment" && token.Language == TokenLanguage.English);
        expected.Should().Contain(token => token.Term == "платеж" && token.Language == TokenLanguage.Russian);
        foreach (var result in results)
        {
            result.Should().Equal(expected);
        }
    }

    private static IEnumerable<string> Terms(string text) =>
        TextAnalyzer.Analyze(text, SearchFields.Lemma).Concat(TextAnalyzer.Analyze(text, SearchFields.Stem))
            .Select(token => token.Term);
}
