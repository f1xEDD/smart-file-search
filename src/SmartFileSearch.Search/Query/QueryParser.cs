using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Lucene.Net.Analysis.TokenAttributes;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Analysis;
using SmartFileSearch.Search.Thesaurus;

namespace SmartFileSearch.Search.Query;

/// <summary>Parses search syntax using the same tokens and offsets as the index.</summary>
public sealed class QueryParser(SearchOptions? options = null) : IQueryParser
{
    private const int MaxConcepts = 64;
    private const int MaxPhraseTokens = 32;
    private const int MaxQueryTokens = 256;
    private static readonly SearchAnalyzer Analyzer = new();
    private readonly SearchOptions _options = options ?? new();

    public ParsedQuery Parse(SearchQuery query, ThesaurusSnapshot thesaurus, CancellationToken cancellationToken) =>
        Parse(query, thesaurus, includeStopWords: false, cancellationToken);

    internal ParsedQuery Parse(SearchQuery query, ThesaurusSnapshot thesaurus, bool includeStopWords,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(query.Text);
        ArgumentNullException.ThrowIfNull(thesaurus);
        cancellationToken.ThrowIfCancellationRequested();

        string text = query.Text;
        var concepts = ImmutableArray.CreateBuilder<Concept>();
        var exclusions = ImmutableArray.CreateBuilder<Concept>();
        var notices = ImmutableArray.CreateBuilder<QueryNotice>();
        bool hadStopWords = false;
        bool excludeNext = false;
        bool negateNext = false;
        int? truncatedAt = null;
        bool stopReading = false;
        int remainingTokens = MaxQueryTokens;
        int conceptLimit = Math.Min(_options.MaxConcepts, MaxConcepts);
        ThesaurusIndex? index = null;
        for (int start = 0; start < text.Length && !stopReading;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int open = text.IndexOf('"', start);
            int end = open < 0 ? text.Length : open;
            ReadTerms(start, end);
            if (open < 0 || stopReading)
            {
                break;
            }

            excludeNext |= IsUnaryMinus(text, open);
            int close = text.IndexOf('"', open + 1);
            end = close < 0 ? text.Length : close;
            int phraseLimit = Math.Min(MaxPhraseTokens, remainingTokens);
            var positions = ReadPositions(text, open + 1, end, phraseLimit, out bool extra, cancellationToken);
            if (positions.Count > 0)
            {
                int phraseEnd = extra ? positions[^1].Token.EndOffset : end;
                Add(text[(open + 1)..phraseEnd].Trim(), ConceptKind.Phrase,
                    string.Join(' ', positions.Select(position => position.Token.Term)));
            }
            else
            {
                excludeNext = false;
            }

            if (extra)
            {
                stopReading |= phraseLimit == remainingTokens;
                truncatedAt ??= stopReading ? MaxQueryTokens : MaxPhraseTokens;
            }

            remainingTokens -= positions.Count;
            if (close < 0)
            {
                notices.Add(new QueryNotice(QueryNoticeCode.UnknownSyntax, ["UnclosedQuote"]));
                break;
            }

            start = close + 1;
        }

        if (truncatedAt is int limit)
        {
            notices.Add(new QueryNotice(QueryNoticeCode.Truncated,
                [limit.ToString(CultureInfo.InvariantCulture)]));
        }

        if (excludeNext && !stopReading)
        {
            notices.Add(new QueryNotice(QueryNoticeCode.UnknownSyntax, ["DanglingNot"]));
        }

        if (concepts.Count == 0)
        {
            var code = exclusions.Count == 0 && hadStopWords ? QueryNoticeCode.StopWordsOnly : QueryNoticeCode.EmptyQuery;
            notices.Add(new QueryNotice(code, exclusions.Count > 0 ? ["ExclusionsOnly"] : []));
        }

        return new ParsedQuery(concepts.ToImmutable(), exclusions.ToImmutable(), notices.ToImmutable());

        void ReadTerms(int start, int end)
        {
            var positions = ReadPositions(text, start, end, remainingTokens, out bool extra, cancellationToken);
            remainingTokens -= positions.Count;
            for (int i = 0; i < positions.Count && !stopReading; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var token = positions[i].Token;
                string original = text[token.StartOffset..token.EndOffset];
                if (original == "NOT" && !IsUnaryMinus(text, token.StartOffset))
                {
                    excludeNext = true;
                    continue;
                }

                bool explicitlyExcluded = excludeNext || IsUnaryMinus(text, token.StartOffset);
                if (!explicitlyExcluded && QueryNegation.IsParticle(token.Term))
                {
                    negateNext = true;
                    int last = FindLongestTerm(i, startsWithParticle: true);
                    if (last > i)
                    {
                        AddDictionaryTerm(i, last);
                        i = last;
                    }

                    continue;
                }

                bool contraction = token.Kind == TokenKind.Word && positions[i].HasNotAlternative &&
                    (original.EndsWith("n't", StringComparison.OrdinalIgnoreCase) ||
                     original.EndsWith("n’t", StringComparison.OrdinalIgnoreCase));
                if (!includeStopWords && !explicitlyExcluded && StopWords.IsStopWord(token.Term, token.Language))
                {
                    hadStopWords = true;
                    negateNext |= contraction;
                    continue;
                }

                excludeNext = explicitlyExcluded;
                if (i + 1 < positions.Count && IsSpacedIdentifier(original, token, positions[i + 1].Token, text))
                {
                    var number = positions[++i].Token;
                    Add(text[token.StartOffset..number.EndOffset], ConceptKind.Identifier, $"{token.Term} {number.Term}");
                }
                else if (token.Kind == TokenKind.IdentifierWhole)
                {
                    Add(original, ConceptKind.Identifier, token.Term);
                }
                else
                {
                    int last = contraction ? i : FindLongestTerm(i);
                    if (last > i)
                    {
                        AddDictionaryTerm(i, last);
                        i = last;
                    }
                    else
                    {
                        Add(original, ConceptKind.Term, token.Term);
                    }
                }

                negateNext |= contraction && !explicitlyExcluded;
            }

            if (extra)
            {
                truncatedAt ??= MaxQueryTokens;
                stopReading = true;
            }

            void AddDictionaryTerm(int first, int last)
            {
                string original = text[positions[first].Token.StartOffset..positions[last].Token.EndOffset];
                Add(original, ConceptKind.Term, string.Join(' ', positions.GetRange(first, last - first + 1)
                    .Select(position => position.Token.Term)));
            }

            int FindLongestTerm(int first, bool startsWithParticle = false)
            {
                if (query.Mode != SearchMode.Smart || first + 1 == positions.Count)
                {
                    return first;
                }

                index ??= ThesaurusIndex.ForSnapshot(thesaurus, cancellationToken);
                var head = positions[first].Token;
                if (index.MaxTermTokens < 2 || !index.HasTermStartingWith(head.Term))
                {
                    return first;
                }

                int longest = first;
                int limit = first + Math.Min(index.MaxTermTokens, positions.Count - first);
                for (int j = first + 1; j < limit; j++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var previous = positions[j - 1].Token;
                    var next = positions[j].Token;
                    if (!HasWhitespaceBetween(text, previous, next) || positions[j].HasNotAlternative ||
                        text.AsSpan(next.StartOffset, next.EndOffset - next.StartOffset).SequenceEqual("NOT") ||
                        (!startsWithParticle && QueryNegation.IsParticle(next.Term)))
                    {
                        break;
                    }

                    string term = text[head.StartOffset..next.EndOffset];
                    if (!index.HasTermStartingWith(term))
                    {
                        break;
                    }

                    if (index.Lookup(term).Count > 0)
                    {
                        longest = j;
                    }
                }

                return longest;
            }
        }

        void Add(string original, ConceptKind kind, string term)
        {
            if (concepts.Count + exclusions.Count >= conceptLimit)
            {
                truncatedAt ??= conceptLimit;
                stopReading = true;
                return;
            }

            var matchKind = kind == ConceptKind.Phrase ? MatchKind.Phrase : MatchKind.Exact;
            var concept = new Concept(original, kind, negateNext && !excludeNext,
                [new QueryExpansion(term, matchKind, _options.GetMatchWeight(matchKind))]);
            (excludeNext ? exclusions : concepts).Add(concept);
            excludeNext = false;
            negateNext = false;
        }
    }

    private static List<TokenPosition> ReadPositions(string text, int start, int end, int limit, out bool extra,
        CancellationToken cancellationToken)
    {
        if (start == end)
        {
            extra = false;
            return [];
        }

        using var stream = Analyzer.GetTokenStream(SearchFields.Exact, new SegmentReader(text, start, end, cancellationToken));
        var term = stream.AddAttribute<ICharTermAttribute>();
        var offset = stream.AddAttribute<IOffsetAttribute>();
        var increment = stream.AddAttribute<IPositionIncrementAttribute>();
        var keyword = stream.AddAttribute<IKeywordAttribute>();
        var type = stream.AddAttribute<ITypeAttribute>();
        var positions = new List<TokenPosition>();
        int position = -1;
        stream.Reset();
        while (stream.IncrementToken())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (increment.PositionIncrement == 0)
            {
                if (term.ToString() == "not")
                {
                    positions[^1] = positions[^1] with { HasNotAlternative = true };
                }

                continue;
            }

            if (positions.Count == limit)
            {
                extra = true;
                return positions;
            }

            position += increment.PositionIncrement;
            string value = term.ToString();
            positions.Add(new TokenPosition(new AnalyzedToken(value, position, start + offset.StartOffset,
                start + offset.EndOffset, TokenText.GetLanguage(value), SearchTokenizer.GetKind(keyword, type))));
        }

        stream.End();
        extra = false;
        return positions;
    }

    private static bool IsUnaryMinus(string text, int offset) =>
        offset > 0 && text[offset - 1] is '-' or '–' or '−' &&
        (offset == 1 || char.IsWhiteSpace(text[offset - 2]) || text[offset - 2] is '(' or '[' or '{' or '"');

    private static bool HasWhitespaceBetween(string text, AnalyzedToken previous, AnalyzedToken next) =>
        previous.EndOffset < next.StartOffset && text.AsSpan(previous.EndOffset, next.StartOffset - previous.EndOffset)
            .Trim().IsEmpty;

    private static bool IsSpacedIdentifier(string original, AnalyzedToken first, AnalyzedToken second, string text) =>
        HasWhitespaceBetween(text, first, second) &&
        original.EnumerateRunes().Count() >= 2 && original.EnumerateRunes().All(Rune.IsUpper) &&
        second.Term.EnumerateRunes().All(Rune.IsDigit);

    private readonly record struct TokenPosition(AnalyzedToken Token, bool HasNotAlternative = false);

    private sealed class SegmentReader(string text, int start, int end, CancellationToken cancellationToken) : TextReader
    {
        private int _offset = start;

        public override int Read()
        {
            if ((_offset & 1023) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            return _offset == end ? -1 : text[_offset++];
        }
    }
}
