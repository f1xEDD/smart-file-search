using System.Collections.Immutable;
using System.Numerics;
using Lucene.Net.Analysis.TokenAttributes;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Analysis;
using SmartFileSearch.Search.Query;

namespace SmartFileSearch.Search.Ranking;

internal sealed class FragmentMatcher : IDisposable
{
    private static readonly TextRange OutsideBody = new(0, 0);
    private static readonly SearchAnalyzer Analyzer = new();
    private readonly FieldPatterns _exact = new(SearchFields.Exact);
    private readonly FieldPatterns _stem = new(SearchFields.Stem);
    private readonly FieldPatterns _lemma = new(SearchFields.Lemma);
    private readonly FieldPatterns _heading = new(SearchFields.Heading);
    private readonly FieldPatterns _headingLemma = new(SearchFields.HeadingLemma);
    private readonly FieldPatterns _markers = new(SearchFields.Lemma);
    private readonly FieldPatterns[] _exclusions = [
        new(SearchFields.Exact), new(SearchFields.Stem), new(SearchFields.Lemma)
    ];
    private readonly Dictionary<string, List<PartialGram>> _partialGrams = new(StringComparer.Ordinal);
    private readonly ThreadLocal<TokenMorphology> _morphology = new(() => new TokenMorphology(), trackAllValues: true);
    private int _partialPatternCount;

    public FragmentMatcher(ParsedQuery query, NegationMarkers markers, CancellationToken cancellationToken)
    {
        for (int index = 0; index < query.Concepts.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Concept concept = query.Concepts[index];
            bool identifier = concept.Kind == ConceptKind.Identifier;
            string[][]? stems = null;
            string[][]? lemmas = null;
            foreach (QueryExpansion expansion in concept.Expansions)
            {
                switch (expansion.Kind)
                {
                    case MatchKind.Exact or MatchKind.Phrase:
                        AddLiteral(expansion.Term);
                        if (concept.Original != expansion.Term)
                        {
                            AddLiteral(concept.Original);
                        }

                        break;
                    case MatchKind.Morphological:
                        stems ??= ReadPositions(concept.Original, SearchFields.Stem);
                        lemmas ??= ReadPositions(concept.Original, SearchFields.Lemma);
                        string[][] stemForm = SelectMorphology(stems);
                        string[][] lemmaForm = SelectMorphology(lemmas);
                        _stem.Add(stemForm, index, expansion);
                        _lemma.Add(lemmaForm, index, expansion);
                        _headingLemma.Add(lemmaForm, index, expansion);
                        break;
                    case MatchKind.Partial:
                        var (grams, minimum) = PartialExpansionStage.SampleGrams(expansion.Term);
                        if (grams.Length > 0)
                        {
                            AddPartial(index, expansion, grams, minimum);
                        }

                        break;
                    default:
                        var exact = ReadPositions(expansion.Term, SearchFields.Exact);
                        if (exact.Length == 1)
                        {
                            _exact.Add(exact, index, expansion);
                            _heading.Add(exact, index, expansion);
                            AddAnalyzed(_stem, null, expansion.Term);
                        }

                        AddAnalyzed(_lemma, _headingLemma, expansion.Term);
                        break;
                }

                void AddLiteral(string text)
                {
                    string[][] positions = ReadPositions(text, SearchFields.Exact, identifier);
                    _exact.Add(positions, index, expansion);
                    _heading.Add(positions, index, expansion);
                }

                void AddAnalyzed(FieldPatterns body, FieldPatterns? heading, string text)
                {
                    string[][] positions = ReadPositions(text, body.Field);
                    body.Add(positions, index, expansion);
                    heading?.Add(positions, index, expansion);
                }

                string[][] SelectMorphology(string[][] positions)
                {
                    if (positions.Length > 1 && expansion.Term == concept.Original)
                    {
                        return positions;
                    }

                    return positions.Length == 1 && positions[0].Contains(expansion.Term, StringComparer.Ordinal)
                        ? [[expansion.Term]]
                        : [];
                }
            }
        }

        if (query.Concepts.Any(concept => concept.IsNegated))
        {
            foreach (string marker in markers.Markers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // T7 provides already analyzed markers, including positional variants for multiword markers.
                _markers.Add(marker.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(term => new[] { term }).ToArray(),
                    -1, null);
            }
        }

        foreach (var exclusion in query.Exclusions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var field in _exclusions)
            {
                field.Add(ReadPositions(exclusion.Original, field.Field, exclusion.Kind == ConceptKind.Identifier), -1, null);
            }
        }
    }

    public bool HasExclusions => _exclusions.Any(patterns => !patterns.IsEmpty);

    public bool ContainsExclusion(string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<AnalyzedToken> exact = TextAnalyzer.Analyze(text, SearchFields.Exact);
        return _exclusions.Any(field => !field.IsEmpty && field.Match(AnalyzeField(exact, field.Field, cancellationToken),
            cancellationToken).Any());
    }

    public MatchEvidence Match(Fragment fragment, int conceptCount, CancellationToken cancellationToken)
    {
        var occurrences = new List<MatchOccurrence>();
        var bodyMarkers = new List<TokenSpan>();
        var headingMarkers = new List<TokenSpan>();
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<AnalyzedToken> body = TextAnalyzer.Analyze(fragment.Text, SearchFields.Exact);
        MatchField(_exact, body, false);
        MatchField(_stem, body, false);
        MatchField(_lemma, body, false, bodyMarkers);
        if (fragment.HeadingText.Length != 0)
        {
            IReadOnlyList<AnalyzedToken> heading = TextAnalyzer.Analyze(fragment.HeadingText, SearchFields.Heading);
            MatchField(_heading, heading, true);
            MatchField(_headingLemma, heading, true, headingMarkers);
        }

        if (_partialPatternCount != 0)
        {
            MatchPartial(fragment.Text, occurrences, cancellationToken);
        }

        MatchOccurrence[] unique = [.. occurrences.Distinct()];
        var best = new MatchOccurrence?[conceptCount];
        foreach (var occurrence in unique)
        {
            int index = occurrence.Match.ConceptIndex;
            if (best[index] is not { } previous || IsBetter(occurrence, previous))
            {
                best[index] = occurrence;
            }
        }

        return new MatchEvidence(unique, best, bodyMarkers, headingMarkers);

        void MatchField(FieldPatterns patterns, IReadOnlyList<AnalyzedToken> exact, bool inHeading,
            List<TokenSpan>? markerSpans = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool findMarkers = markerSpans is not null && !_markers.IsEmpty;
            if (patterns.IsEmpty && !findMarkers)
            {
                return;
            }

            var tokens = AnalyzeField(exact, patterns.Field, cancellationToken);
            foreach (var (pattern, span) in patterns.Match(tokens, cancellationToken))
            {
                var offsets = new TextRange(span.First.StartOffset, span.Last.EndOffset);
                var match = new TermMatch(pattern.ConceptIndex, pattern.Expansion!, span.First.Position,
                    inHeading ? OutsideBody : offsets, inHeading);
                occurrences.Add(new MatchOccurrence(match, span.Last.Position, offsets));
            }

            if (findMarkers)
            {
                foreach (var (_, span) in _markers.Match(tokens, cancellationToken))
                {
                    markerSpans!.Add(new TokenSpan(span.First.Position, span.Last.Position));
                }
            }
        }
    }

    private IReadOnlyList<AnalyzedToken> AnalyzeField(IReadOnlyList<AnalyzedToken> exact, string field,
        CancellationToken cancellationToken) => field switch
        {
            SearchFields.Stem => _morphology.Value!.Analyze(exact, useLemmas: false, cancellationToken),
            SearchFields.Lemma or SearchFields.HeadingLemma => _morphology.Value!.Analyze(exact, useLemmas: true, cancellationToken),
            _ => exact
        };

    public void Dispose()
    {
        foreach (var morphology in _morphology.Values)
        {
            morphology.Dispose();
        }

        _morphology.Dispose();
    }

    private void AddPartial(int conceptIndex, QueryExpansion expansion, string[] grams, int minimum)
    {
        var pattern = new PartialPattern(_partialPatternCount++, conceptIndex, expansion, minimum);
        for (int i = 0; i < grams.Length; i++)
        {
            if (!_partialGrams.TryGetValue(grams[i], out var entries))
            {
                entries = [];
                _partialGrams.Add(grams[i], entries);
            }

            entries.Add(new PartialGram(pattern, 1u << i));
        }
    }

    private void MatchPartial(string text, List<MatchOccurrence> occurrences, CancellationToken cancellationToken)
    {
        using var stream = Analyzer.GetTokenStream(SearchFields.Ngram, text);
        var term = stream.AddAttribute<ICharTermAttribute>();
        var offset = stream.AddAttribute<IOffsetAttribute>();
        var increment = stream.AddAttribute<IPositionIncrementAttribute>();
        var grams = _partialGrams.GetAlternateLookup<ReadOnlySpan<char>>();
        var seen = new uint[_partialPatternCount];
        int position = -1;
        int start = -1;
        int end = -1;
        stream.Reset();
        while (stream.IncrementToken())
        {
            if (increment.PositionIncrement != 0 || offset.StartOffset != start || offset.EndOffset != end)
            {
                cancellationToken.ThrowIfCancellationRequested();
                position += increment.PositionIncrement;
                start = offset.StartOffset;
                end = offset.EndOffset;
                Array.Clear(seen);
            }

            if (!grams.TryGetValue(term.Buffer.AsSpan(0, term.Length), out var entries))
            {
                continue;
            }

            foreach (var (pattern, bit) in entries)
            {
                ref uint matched = ref seen[pattern.Index];
                if ((matched & bit) != 0)
                {
                    continue;
                }

                matched |= bit;
                if (BitOperations.PopCount(matched) == pattern.Minimum)
                {
                    var offsets = new TextRange(start, end);
                    var match = new TermMatch(pattern.ConceptIndex, pattern.Expansion, position, offsets, false);
                    occurrences.Add(new MatchOccurrence(match, position, offsets));
                }
            }
        }

        stream.End();
    }

    private static bool IsBetter(MatchOccurrence occurrence, MatchOccurrence previous)
    {
        TermMatch match = occurrence.Match;
        TermMatch other = previous.Match;
        int comparison = match.Expansion.Weight.CompareTo(other.Expansion.Weight);
        if (comparison != 0)
        {
            return comparison > 0;
        }

        comparison = match.Expansion.Kind.CompareTo(other.Expansion.Kind);
        if (comparison != 0)
        {
            return comparison < 0;
        }

        if (match.InHeading != other.InHeading)
        {
            return !match.InHeading;
        }

        comparison = match.TokenPosition.CompareTo(other.TokenPosition);
        return comparison != 0 ? comparison < 0 :
            StringComparer.Ordinal.Compare(match.Expansion.Term, other.Expansion.Term) < 0;
    }

    private static string[][] ReadPositions(string text, string field, bool wholeOnly = false) =>
        [.. TextAnalyzer.Analyze(text, field).GroupBy(token => token.Position)
            .Select(position => (wholeOnly ? position.Take(1) : position).Select(token => token.Term)
                .Distinct(StringComparer.Ordinal).ToArray())];

    private sealed record TokenPattern(int ConceptIndex, QueryExpansion? Expansion, string[][] Positions);
    private sealed record PartialPattern(int Index, int ConceptIndex, QueryExpansion Expansion, int Minimum);
    private readonly record struct PartialGram(PartialPattern Pattern, uint Bit);

    private sealed class FieldPatterns(string field)
    {
        private readonly Dictionary<string, List<TokenPattern>> _byFirstTerm = new(StringComparer.Ordinal);

        public string Field { get; } = field;
        public bool IsEmpty => _byFirstTerm.Count == 0;

        public void Add(string[][] positions, int conceptIndex, QueryExpansion? expansion)
        {
            if (positions.Length == 0)
            {
                return;
            }

            var pattern = new TokenPattern(conceptIndex, expansion, positions);
            foreach (string term in positions[0])
            {
                if (!_byFirstTerm.TryGetValue(term, out var patterns))
                {
                    patterns = [];
                    _byFirstTerm.Add(term, patterns);
                }

                patterns.Add(pattern);
            }
        }

        public IEnumerable<(TokenPattern Pattern, (AnalyzedToken First, AnalyzedToken Last) Span)> Match(
            IReadOnlyList<AnalyzedToken> tokens, CancellationToken cancellationToken)
        {
            if (IsEmpty)
            {
                yield break;
            }

            for (int i = 0; i < tokens.Count; i++)
            {
                if ((i & 127) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                AnalyzedToken first = tokens[i];
                if (!_byFirstTerm.TryGetValue(first.Term, out var patterns))
                {
                    continue;
                }

                foreach (var pattern in patterns)
                {
                    if (TryMatchRest(tokens, i, pattern.Positions, out var last))
                    {
                        yield return (pattern, (first, last));
                    }
                }
            }
        }

        private static bool TryMatchRest(IReadOnlyList<AnalyzedToken> tokens, int start, string[][] positions,
            out AnalyzedToken last)
        {
            last = tokens[start];
            int firstPosition = last.Position;
            int next = start + 1;
            for (int i = 1; i < positions.Length; i++)
            {
                int requiredPosition = firstPosition + i;
                while (next < tokens.Count && (tokens[next].Position < requiredPosition ||
                    (tokens[next].Position == requiredPosition &&
                     !positions[i].Contains(tokens[next].Term, StringComparer.Ordinal))))
                {
                    next++;
                }

                if (next == tokens.Count || tokens[next].Position != requiredPosition)
                {
                    return false;
                }

                last = tokens[next++];
            }

            return true;
        }
    }
}

internal sealed record MatchEvidence(
    MatchOccurrence[] Occurrences,
    MatchOccurrence?[] Best,
    List<TokenSpan> BodyMarkers,
    List<TokenSpan> HeadingMarkers)
{
    public ImmutableArray<TermMatch> Matches => [.. Occurrences.Select(occurrence => occurrence.Match)];
}

internal readonly record struct MatchOccurrence(TermMatch Match, int EndPosition, TextRange SourceOffsets);

internal readonly record struct TokenSpan(int Start, int End);
