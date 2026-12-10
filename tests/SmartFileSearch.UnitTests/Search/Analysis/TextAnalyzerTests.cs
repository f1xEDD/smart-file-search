using AwesomeAssertions;
using SmartFileSearch.Search.Analysis;
using Xunit;

namespace SmartFileSearch.UnitTests.Search.Analysis;

public sealed class TextAnalyzerTests
{
    [Theory]
    [InlineData("платёж", "платеж")]
    [InlineData("платежа", "платеж")]
    [InlineData("платежами", "платежи")]
    [InlineData("платежей", "платежей")]
    [Trait("AC", "AC-04")]
    public void Analyze_RussianPaymentForm_HasDictionaryLemmaAndCommonSnowballStem(string form, string lemma)
    {
        TextAnalyzer.Analyze(form, SearchFields.Lemma).Select(token => token.Term).Should().Equal(lemma);
        TextAnalyzer.Analyze(form, SearchFields.Stem).Select(token => token.Term).Should().Equal("платеж");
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
    public void Analyze_HunspellBufferWriteCompatibility_KnownRussianWordsKeepLemmasDistinctFromSnowball()
    {
        const string text = "выдан выдача доставка";
        TextAnalyzer.Analyze(text, SearchFields.Lemma)
            .Select(token => token.Term).Should().Equal("выданный", "выдача", "доставка");
        TextAnalyzer.Analyze(text, SearchFields.Stem)
            .Select(token => token.Term).Should().Equal("выда", "выдач", "доставк");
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
    [InlineData("v2.3.1", "v2.3.1", "v2|3|1")]
    [InlineData("192.168.0.1", "192.168.0.1", "192|168|0|1")]
    [InlineData("A-12/3", "a-12/3", "A|12|3")]
    [InlineData("MAX_PATH", "max_path", "MAX|PATH")]
    [InlineData("user_id", "user_id", "user|id")]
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
        tokens[0].Kind.Should().Be(TokenKind.IdentifierWhole);
        tokens.Skip(1).SkipLast(1).Should().OnlyContain(token => token.Kind == TokenKind.IdentifierPart);
        tokens[^1].Position.Should().Be(1);
    }

    [Fact]
    [Trait("AC", "AC-16")]
    public void Analyze_SpacedIdentifiersAndMixedWords_PreservesAdjacentPositions()
    {
        TextAnalyzer.Analyze("ISO 9001; ГОСТ 34: X100 руEN abc.def", SearchFields.Exact).Should().Equal(
            new AnalyzedToken("iso", 0, 0, 3, TokenLanguage.English),
            new AnalyzedToken("9001", 1, 4, 8, TokenLanguage.None, TokenKind.IdentifierWhole),
            new AnalyzedToken("гост", 2, 10, 14, TokenLanguage.Russian),
            new AnalyzedToken("34", 3, 15, 17, TokenLanguage.None, TokenKind.IdentifierWhole),
            new AnalyzedToken("x100", 4, 19, 23, TokenLanguage.None, TokenKind.IdentifierWhole),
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

    [Fact]
    [Trait("AC", "AC-16")]
    public void Analyze_MultiletterCompatibilitySymbols_AreSeparatorsWithOriginalOffsets()
    {
        TextAnalyzer.Analyze("Договор №123 и № 5, Word™", SearchFields.Exact).Should().Equal(
            new AnalyzedToken("договор", 0, 0, 7, TokenLanguage.Russian),
            new AnalyzedToken("123", 1, 9, 12, TokenLanguage.None, TokenKind.IdentifierWhole),
            new AnalyzedToken("и", 2, 13, 14, TokenLanguage.Russian),
            new AnalyzedToken("5", 3, 17, 18, TokenLanguage.None, TokenKind.IdentifierWhole),
            new AnalyzedToken("word", 4, 20, 24, TokenLanguage.English));
        TextAnalyzer.Analyze("a℠b℡c㎏d Ⓐ ①", SearchFields.Exact).Select(token => token.Term)
            .Should().Equal("a", "b", "c", "d", "a", "1");
    }

    [Theory]
    [InlineData("ivan.petrov@bank.ru", "ivan|petrov|bank|ru")]
    [InlineData("First-name_last@sub-domain.test", "first|name|last|sub|domain|test")]
    [Trait("AC", "AC-16")]
    public void Analyze_EmailWithTrailingPunctuation_EmitsWholeAndPartsAtOnePosition(string email, string parts)
    {
        string text = $"Пишите: {email}.";
        var tokens = TextAnalyzer.Analyze(text, SearchFields.Lemma).Where(token => token.Position == 1).ToArray();
        tokens.Select(token => token.Term).Should().Equal([email.ToLowerInvariant(), .. parts.Split('|')]);
        tokens.Should().OnlyContain(token => token.Position == 1);
        tokens[0].Should().Be(new AnalyzedToken(email.ToLowerInvariant(), 1, 8, text.Length - 1,
            TokenLanguage.None, TokenKind.IdentifierWhole));
        tokens.Skip(1).Should().OnlyContain(token => token.Kind == TokenKind.IdentifierPart);
    }

    [Theory]
    [InlineData(SearchFields.Lemma, "бизнес-процессов", "бизнес-процесс", "процесс")]
    [InlineData(SearchFields.Stem, "бизнес-процессов", "бизнес-процесс", "процесс")]
    [InlineData(SearchFields.Lemma, "e-mails", "e-mail", "mail")]
    [InlineData(SearchFields.Stem, "e-mails", "e-mail", "mail")]
    [Trait("AC", "AC-16")]
    public void Analyze_HyphenatedWord_AppliesMorphologyToWholeAndParts(
        string field, string inflected, string whole, string part)
    {
        var tokens = TextAnalyzer.Analyze(inflected, field);
        tokens.Should().Contain(token => token.Term == whole && token.StartOffset == 0 &&
            token.EndOffset == inflected.Length);
        tokens.Should().Contain(token => token.Term == part && token.StartOffset > 0 &&
            token.EndOffset == inflected.Length);
        tokens.Should().OnlyContain(token => token.Kind == TokenKind.Word && token.Position == 0);
        TextAnalyzer.Analyze(whole, field).Should().Contain(token => token.Term == whole);
        TextAnalyzer.Analyze("ERR-1024", field).Should().Equal(TextAnalyzer.Analyze("ERR-1024", SearchFields.Exact));
    }

    [Fact]
    [Trait("AC", "AC-16")]
    public void Analyze_FormatCharactersInsideAndAtEdges_KeepsOnlyInternalCharactersInSpan()
    {
        const string text = "\uFEFFword\u00AD пла\u200Bтежа a\u200Cb\u200Dc\u2060d\uFEFFe";
        var tokens = TextAnalyzer.Analyze(text, SearchFields.Exact);
        tokens.Select(token => token.Term).Should().Equal("word", "платежа", "abcde");
        tokens.Select(token => text[token.StartOffset..token.EndOffset])
            .Should().Equal("word", "пла\u200Bтежа", "a\u200Cb\u200Dc\u2060d\uFEFFe");
        tokens[0].StartOffset.Should().Be(1);
    }

    [Theory]
    [InlineData(SearchFields.Exact)]
    [InlineData(SearchFields.Stem)]
    [InlineData(SearchFields.Lemma)]
    [Trait("AC", "AC-16")]
    public void Analyze_CyrillicAccentsAndLatinLookAlikes_NormalizesOnlyOrdinaryCyrillicWords(string field)
    {
        const string text = "плaте\u0301жа но\u0300вый";
        var accented = TextAnalyzer.Analyze(text, field);
        accented.Select(token => token.Term)
            .Should().Equal(TextAnalyzer.Analyze("платежа новый", field).Select(token => token.Term));
        accented[0].EndOffset.Should().Be(8);
        TextAnalyzer.Analyze("плaтеж-7", field).Should().Contain(token => token.Term == "плaтеж-7");
        TextAnalyzer.Analyze("cafe\u0301 й е\u0308 и\u0300 е\u0300", SearchFields.Exact).Select(token => token.Term)
            .Should().Equal("café", "й", "е", "и", "е");
    }

    [Theory]
    [InlineData("3,14", "3,14", "3|14")]
    [InlineData("10:30", "10:30", "10|30")]
    [InlineData("1 000 000", "1 000 000", "1|000")]
    [InlineData("123\u00A0456\u202F789", "123 456 789", "123|456|789")]
    [Trait("AC", "AC-16")]
    public void Analyze_SeparatedNumber_EmitsWholeWithUniquePartsAtOnePosition(string text, string whole, string parts)
    {
        var tokens = TextAnalyzer.Analyze(text, SearchFields.Exact);
        tokens.Select(token => token.Term).Should().Equal([whole, .. parts.Split('|')]);
        tokens.Should().OnlyContain(token => token.Position == 0);
        tokens[0].Kind.Should().Be(TokenKind.IdentifierWhole);
        tokens[0].EndOffset.Should().Be(text.Length);
        TextAnalyzer.Analyze("1 00 5: word", SearchFields.Exact).Select(token => token.Term)
            .Should().Equal("1", "00", "5", "word");
        TextAnalyzer.Analyze("ERR-1024 567", SearchFields.Exact).Select(token => token.Term)
            .Should().Equal("err-1024", "err", "1024", "567");
    }

    [Fact]
    [Trait("AC", "AC-16")]
    public void Analyze_RepeatedIdentifierParts_DeduplicatesPartsAndNgramsPerPosition()
    {
        TextAnalyzer.Analyze("1.1.1.1", SearchFields.Exact).Select(token => token.Term)
            .Should().Equal("1.1.1.1", "1");
        var tokens = TextAnalyzer.Analyze("user_id_user_abcdef_abcdef user_id_user_abcdef_abcdef", SearchFields.Ngram);
        var groups = tokens.GroupBy(token => token.Position).ToArray();
        groups.Select(group => group.Key).Should().Equal(0, 1);
        foreach (var group in groups)
        {
            group.Select(token => token.Term).Should().OnlyHaveUniqueItems();
            group.Should().Contain(token => token.Term == "abc");
            group.Should().Contain(token => token.Kind == TokenKind.IdentifierWhole);
        }
    }

    [Fact]
    [Trait("AC", "AC-16")]
    public void Analyze_EnglishContractions_EmitBaseAndNotAtTheSamePosition()
    {
        const string text = "doesn't can’t won't works";
        var tokens = TextAnalyzer.Analyze(text, SearchFields.Exact);
        tokens.Select(token => token.Term).Should().Equal("does", "not", "can", "not", "will", "not", "works");
        tokens.Select(token => token.Position).Should().Equal(0, 0, 1, 1, 2, 2, 3);
        tokens.Select(token => text[token.StartOffset..token.EndOffset])
            .Should().Equal("doesn't", "doesn't", "can’t", "can’t", "won't", "won't", "works");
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

}
