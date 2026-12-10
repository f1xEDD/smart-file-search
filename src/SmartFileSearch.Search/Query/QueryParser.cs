using System.Collections.Immutable;
using System.Text;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Analysis;
using SmartFileSearch.Search.Thesaurus;

namespace SmartFileSearch.Search.Query;

/// <summary>Parses search syntax using the same tokens and offsets as the index.</summary>
public sealed class QueryParser(SearchOptions? options = null) : IQueryParser
{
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
        bool truncated = false;
        ThesaurusIndex? index = null;
        for (int start = 0; start < text.Length && !truncated;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int open = text.IndexOf('"', start);
            int end = open < 0 ? text.Length : open;
            ReadTerms(text[start..end]);
            if (open < 0 || truncated)
            {
                break;
            }

            excludeNext |= IsUnaryMinus(text, open);
            int close = text.IndexOf('"', open + 1);
            end = close < 0 ? text.Length : close;
            string phrase = text[(open + 1)..end].Trim();
            var tokens = TextAnalyzer.Analyze(phrase, SearchFields.Exact);
            if (tokens.Count > 0)
            {
                Add(phrase, ConceptKind.Phrase, CanonicalText(tokens));
            }

            if (close < 0)
            {
                notices.Add(new QueryNotice(QueryNoticeCode.UnknownSyntax, ["UnclosedQuote"]));
                break;
            }

            start = close + 1;
        }

        if (truncated)
        {
            notices.Add(new QueryNotice(QueryNoticeCode.Truncated,
                [_options.MaxConcepts.ToString(System.Globalization.CultureInfo.InvariantCulture)]));
        }

        if (concepts.Count == 0)
        {
            var code = exclusions.Count == 0 && hadStopWords ? QueryNoticeCode.StopWordsOnly : QueryNoticeCode.EmptyQuery;
            notices.Add(new QueryNotice(code, exclusions.Count > 0 ? ["ExclusionsOnly"] : []));
        }

        return new ParsedQuery(concepts.ToImmutable(), exclusions.ToImmutable(), notices.ToImmutable());

        void ReadTerms(string segment)
        {
            var positions = TextAnalyzer.Analyze(segment, SearchFields.Exact).GroupBy(token => token.Position).ToArray();
            for (int i = 0; i < positions.Length && !truncated; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var token = positions[i].First();
                string original = segment[token.StartOffset..token.EndOffset];
                if (original == "NOT" && !IsUnaryMinus(segment, token.StartOffset))
                {
                    excludeNext = true;
                    continue;
                }

                bool explicitlyExcluded = excludeNext || IsUnaryMinus(segment, token.StartOffset);
                if (!explicitlyExcluded && QueryNegation.IsParticle(token.Term))
                {
                    negateNext = true;
                    continue;
                }

                bool contraction = token.Kind == TokenKind.Word && positions[i].Any(alternative => alternative.Term == "not") &&
                    (original.EndsWith("n't", StringComparison.OrdinalIgnoreCase) ||
                     original.EndsWith("n’t", StringComparison.OrdinalIgnoreCase));
                if (!includeStopWords && !explicitlyExcluded && StopWords.IsStopWord(token.Term, token.Language))
                {
                    hadStopWords = true;
                    negateNext |= contraction;
                    continue;
                }

                excludeNext = explicitlyExcluded;
                if (i + 1 < positions.Length && IsSpacedIdentifier(original, token, positions[i + 1].First(), segment))
                {
                    var number = positions[++i].First();
                    Add(segment[token.StartOffset..number.EndOffset], ConceptKind.Identifier, $"{token.Term} {number.Term}");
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
                        var tail = positions[last].First();
                        Add(segment[token.StartOffset..tail.EndOffset], ConceptKind.Term,
                            string.Join(' ', positions[i..(last + 1)].Select(position => position.First().Term)));
                        i = last;
                    }
                    else
                    {
                        Add(original, ConceptKind.Term, token.Term);
                    }
                }

                negateNext |= contraction && !explicitlyExcluded;
            }

            int FindLongestTerm(int first)
            {
                if (first + 1 == positions.Length)
                {
                    return first;
                }

                index ??= ThesaurusIndex.ForSnapshot(thesaurus, cancellationToken);
                var head = positions[first].First();
                if (index.MaxTermTokens < 2 || !index.HasTermStartingWith(head.Term))
                {
                    return first;
                }

                int longest = first;
                int limit = first + Math.Min(index.MaxTermTokens, positions.Length - first);
                for (int j = first + 1; j < limit; j++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var previous = positions[j - 1].First();
                    var next = positions[j].First();
                    if (!HasWhitespaceBetween(segment, previous, next) || QueryNegation.IsParticle(next.Term) ||
                        positions[j].Any(alternative => alternative.Term == "not"))
                    {
                        break;
                    }

                    string term = segment[head.StartOffset..next.EndOffset];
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
            if (concepts.Count + exclusions.Count >= _options.MaxConcepts)
            {
                truncated = true;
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

    private static string CanonicalText(IReadOnlyList<AnalyzedToken> tokens) =>
        string.Join(' ', tokens.DistinctBy(token => token.Position).Select(token => token.Term));

    private static bool IsUnaryMinus(string text, int offset) =>
        offset > 0 && text[offset - 1] == '-' &&
        (offset == 1 || char.IsWhiteSpace(text[offset - 2]) || text[offset - 2] is '(' or '[' or '{' or '"');

    private static bool HasWhitespaceBetween(string text, AnalyzedToken previous, AnalyzedToken next) =>
        previous.EndOffset < next.StartOffset && text.AsSpan(previous.EndOffset, next.StartOffset - previous.EndOffset)
            .Trim().IsEmpty;

    private static bool IsSpacedIdentifier(string original, AnalyzedToken first, AnalyzedToken second, string text) =>
        HasWhitespaceBetween(text, first, second) &&
        original.EnumerateRunes().Count() >= 2 && original.EnumerateRunes().All(Rune.IsUpper) &&
        second.Term.EnumerateRunes().All(Rune.IsDigit);
}
