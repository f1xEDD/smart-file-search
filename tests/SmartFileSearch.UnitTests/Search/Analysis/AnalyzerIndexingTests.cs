using System.Globalization;
using AwesomeAssertions;
using Lucene.Net.Analysis;
using Lucene.Net.Analysis.TokenAttributes;
using Lucene.Net.Documents;
using Lucene.Net.Index;
using Lucene.Net.Store;
using Lucene.Net.Util;
using SmartFileSearch.Search.Analysis;
using Xunit;

namespace SmartFileSearch.UnitTests.Search.Analysis;

public sealed class AnalyzerIndexingTests
{
    private const int TokenCap = 255;
    private static readonly string[] Fields =
    [
        SearchFields.Exact, SearchFields.Stem, SearchFields.Lemma, SearchFields.Ngram,
        SearchFields.Heading, SearchFields.HeadingLemma
    ];

    [Fact]
    [Trait("AC", "AC-16")]
    public void Analyze_LongRunsAndIdentifierChains_EmitsBoundedTermsAndIndexesOffsetsInEveryField()
    {
        string longWord = new('a', 40_000);
        string longChain = string.Join('.', Enumerable.Range(0, 5000)
            .Select(number => number.ToString(CultureInfo.InvariantCulture)));
        string expandingRun = new('ﬁ', 260);
        string astralRun = string.Concat(Enumerable.Repeat("𐐀", 130));
        string[] inputs = [longWord, longChain, expandingRun, astralRun];

        WithOffsetIndex(inputs);
        var wordTokens = TextAnalyzer.Analyze(longWord, SearchFields.Exact);
        wordTokens.Select(token => token.Term.Length).Should()
            .Equal(Enumerable.Repeat(TokenCap, 40_000 / TokenCap).Append(40_000 % TokenCap));
        wordTokens.Select(token => token.Position).Should().Equal(Enumerable.Range(0, wordTokens.Count));
        wordTokens.Select(token => token.StartOffset).Should()
            .Equal(Enumerable.Range(0, wordTokens.Count).Select(position => position * TokenCap));

        var chainTokens = TextAnalyzer.Analyze(longChain, SearchFields.Exact);
        chainTokens.Select(token => token.Term).Should().Equal(longChain.Split('.'));
        chainTokens.Select(token => token.Position).Should().Equal(Enumerable.Range(0, 5000));
        chainTokens.Should().OnlyContain(token => token.Kind == TokenKind.Word);
    }

    [Theory]
    [InlineData(32, 1, true)]
    [InlineData(33, 1, false)]
    [InlineData(2, 127, true)]
    [InlineData(2, 128, false)]
    [Trait("AC", "AC-16")]
    public void Analyze_IdentifierAtPartOrLengthBoundary_EmitsWholeOnlyWithinBothCaps(
        int parts, int partLength, bool emitsWhole)
    {
        string part = new('1', partLength);
        string text = string.Join('.', Enumerable.Repeat(part, parts));
        var tokens = TextAnalyzer.Analyze(text, SearchFields.Exact);
        if (emitsWhole)
        {
            tokens.Select(token => token.Term).Should().Equal(text, part);
            tokens.Select(token => token.Kind).Should().Equal(TokenKind.IdentifierWhole, TokenKind.IdentifierPart);
        }
        else
        {
            tokens.Select(token => token.Term).Should().Equal(Enumerable.Repeat(part, parts));
            tokens.Select(token => token.Position).Should().Equal(Enumerable.Range(0, parts));
        }
    }

    [Fact]
    [Trait("AC", "AC-16")]
    public void Analyze_SeededUnicodeInputs_EveryFieldHasStablePositionsAndOriginalOffsets()
    {
        string[] fragments =
        [
            "пла", "тёж", "Ж", "Ё", "e", "word", "mail", "7", "000", "ñ", "ﬁ", "①", "²", "№", "™",
            "𐐀", "😀", "\uD800", "\uDC00", "\u0300", "\u0301", "\u0308", "\u20DD", "\u00AD",
            "\u200B", "\u200C", "\u200D", "\u2060", "\uFEFF", "\r\n", ".", "-", "‑", "/", ",",
            ":", "_", "@", "'", "’", " ", "\u00A0", "\u202F"
        ];
        var random = new Random(821282);
        var inputs = new List<string>
        {
            "", " \u00AD\u200B\uFEFF", "🧪\uD800№\uDC00\uFEFFёж\u00AD",
            "\u00AD①\u200B.2\r\nпла\u0301тёж\u00AD"
        };
        for (int sample = 0; sample < 240; sample++)
        {
            int length = random.Next(1, 160);
            inputs.Add(string.Concat(Enumerable.Range(0, length).Select(_ => fragments[random.Next(fragments.Length)])));
        }

        WithOffsetIndex(inputs);
    }

    private static void WithOffsetIndex(IReadOnlyList<string> inputs)
    {
        using var directory = new RAMDirectory();
        using var analyzer = new SearchAnalyzer();
        using var writer = new IndexWriter(directory, new IndexWriterConfig(LuceneVersion.LUCENE_48, analyzer));
        var fieldType = new FieldType
        {
            IsIndexed = true,
            IsTokenized = true,
            IndexOptions = IndexOptions.DOCS_AND_FREQS_AND_POSITIONS_AND_OFFSETS
        };
        fieldType.Freeze();

        foreach (string text in inputs)
        {
            var document = new Document();
            foreach (string field in Fields)
            {
                VerifyTokenStream(analyzer, text, field);
                var first = TextAnalyzer.Analyze(text, field);
                TextAnalyzer.Analyze(text, field).Should().Equal(first);
                document.Add(new Field(field, text, fieldType));
            }

            writer.AddDocument(document);
        }

        writer.Commit();
        using DirectoryReader reader = DirectoryReader.Open(directory);
        reader.NumDocs.Should().Be(inputs.Count);
    }

    private static void VerifyTokenStream(SearchAnalyzer analyzer, string text, string field)
    {
        using TokenStream stream = analyzer.GetTokenStream(field, text);
        var term = stream.AddAttribute<ICharTermAttribute>();
        var offset = stream.AddAttribute<IOffsetAttribute>();
        var position = stream.AddAttribute<IPositionIncrementAttribute>();
        stream.Reset();
        int previousStart = 0;
        int previousPosition = -1;
        while (stream.IncrementToken())
        {
            term.Length.Should().BeInRange(1, TokenCap);
            offset.StartOffset.Should().BeInRange(previousStart, text.Length - 1);
            offset.EndOffset.Should().BeInRange(offset.StartOffset + 1, text.Length);
            position.PositionIncrement.Should().BeGreaterThanOrEqualTo(previousPosition < 0 ? 1 : 0);
            previousStart = offset.StartOffset;
            previousPosition += position.PositionIncrement;
        }

        stream.End();
        offset.StartOffset.Should().Be(text.Length);
        offset.EndOffset.Should().Be(text.Length);
    }
}
