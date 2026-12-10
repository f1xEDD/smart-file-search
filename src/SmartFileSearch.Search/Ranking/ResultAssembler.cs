using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Text;

namespace SmartFileSearch.Search.Ranking;

internal static class ResultAssembler
{
    public static ImmutableArray<SearchResult> Assemble(List<RankedFragment> relevant, FragmentMatcher matcher,
        double dedupOverlap, int maxMergedChars, int maxResults, CancellationToken cancellationToken)
    {
        var distinct = new List<RankedFragment>();
        foreach (var fragment in relevant.OrderByDescending(fragment => SortScore(fragment.Score))
            .ThenBy(fragment => fragment.Fragment.FragmentId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!distinct.Any(better => Duplicates(better.Fragment.Location, fragment.Fragment.Location, dedupOverlap)))
            {
                distinct.Add(fragment);
            }
        }

        var groups = new List<ResultGroup>();
        foreach (var fragment in distinct.OrderBy(fragment => fragment.Fragment.FragmentId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (groups.Count == 0 || !groups[^1].TryAppend(fragment, maxMergedChars))
            {
                groups.Add(new ResultGroup(fragment));
            }
        }

        if (groups.Count == 0)
        {
            return [];
        }

        if (matcher.HasExclusions)
        {
            groups = [.. groups.SelectMany(group => group.PreserveExclusions(matcher, cancellationToken))];
        }

        double best = Math.Max(groups.Max(group => group.Winner.Score), 1e-9);
        return [.. groups.OrderByDescending(group => SortScore(group.Winner.Score)).ThenBy(group => group.FirstId)
            .Take(maxResults).Select(group => group.Build(best, cancellationToken))];
    }

    private static double SortScore(double score) => Math.Round(score, 9);

    private static bool Duplicates(SourceLocation left, SourceLocation right, double overlapThreshold)
    {
        long overlap = Math.Min(left.CharEnd, right.CharEnd) - Math.Max(left.CharStart, right.CharStart);
        long smaller = Math.Min(left.CharEnd - left.CharStart, right.CharEnd - right.CharStart);
        return overlap > smaller * overlapThreshold;
    }

    private static RelevanceTier GetTier(double score, double coverage, double best) =>
        score >= 0.8 * best && coverage >= 0.67 ? RelevanceTier.High :
        score >= 0.5 * best && coverage >= 0.5 ? RelevanceTier.Medium : RelevanceTier.Low;

    private static TextRange SelectSnippet(string text, ConceptHit[] hits, CancellationToken cancellationToken)
    {
        var sentences = SentenceSplitter.Split(text).ToArray();
        if (sentences.Length == 0)
        {
            return new TextRange(0, text.Length);
        }

        int bestStart = sentences[0].Start.Value;
        int bestEnd = sentences[0].End.Value;
        int bestCount = 0;
        int bestConceptCount = 0;
        int firstHit = 0;
        var concepts = new HashSet<int>();
        for (int i = 0; i < sentences.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int start = sentences[i].Start.Value;
            while (firstHit < hits.Length && hits[firstHit].Range.Start < start)
            {
                firstHit++;
            }

            for (int j = i; j < Math.Min(sentences.Length, i + 3); j++)
            {
                int end = sentences[j].End.Value;
                int count = 0;
                TextRange? previous = null;
                concepts.Clear();
                for (int hit = firstHit; hit < hits.Length && hits[hit].Range.Start < end; hit++)
                {
                    var (conceptIndex, range) = hits[hit];
                    if (range.End <= end)
                    {
                        concepts.Add(conceptIndex);
                        count += range == previous ? 0 : 1;
                        previous = range;
                    }
                }

                long density = (long)count * (bestEnd - bestStart);
                long bestDensity = (long)bestCount * (end - start);
                if (concepts.Count > bestConceptCount || (concepts.Count == bestConceptCount &&
                    (density > bestDensity || (density == bestDensity && count > bestCount))))
                {
                    (bestStart, bestEnd, bestCount) = (start, end, count);
                    bestConceptCount = concepts.Count;
                }
            }
        }

        return new TextRange(bestStart, bestEnd);
    }

    private static ImmutableArray<TextRange> MergeHighlights(TextRange[] hits)
    {
        var highlights = ImmutableArray.CreateBuilder<TextRange>();
        foreach (var hit in hits)
        {
            if (highlights.Count > 0 && hit.Start < highlights[^1].End)
            {
                if (hit.End > highlights[^1].End)
                {
                    highlights[^1] = new TextRange(highlights[^1].Start, hit.End);
                }
            }
            else
            {
                highlights.Add(hit);
            }
        }

        return highlights.ToImmutable();
    }

    private sealed class ResultGroup(RankedFragment first)
    {
        private readonly List<RankedFragment> _fragments = [first];
        private string? _text;

        public int FirstId => _fragments[0].Fragment.FragmentId;
        public RankedFragment Winner { get; private set; } = first;

        public bool TryAppend(RankedFragment next, int maxMergedChars)
        {
            var firstFragment = _fragments[0].Fragment;
            var nextFragment = next.Fragment;
            var left = firstFragment.Location;
            var right = nextFragment.Location;
            if (_fragments.Count != 1 || firstFragment.NextId != nextFragment.FragmentId ||
                right.CharStart > left.CharEnd || right.CharStart < left.CharStart)
            {
                return false;
            }

            bool consistentLengths = firstFragment.Text.Length == left.CharEnd - left.CharStart &&
                nextFragment.Text.Length == right.CharEnd - right.CharStart;
            Debug.Assert(consistentLengths, "Fragment text length must match its source offsets before merging.");
            if (!consistentLengths || Math.Max(left.CharEnd, right.CharEnd) - left.CharStart > maxMergedChars)
            {
                return false;
            }

            _fragments.Add(next);
            if (next.Score > Winner.Score)
            {
                Winner = next;
            }

            return true;
        }

        public IEnumerable<ResultGroup> PreserveExclusions(FragmentMatcher matcher, CancellationToken cancellationToken)
        {
            // Joining otherwise admissible fragments can complete an excluded word or phrase at a boundary.
            if (_fragments.Count > 1 && matcher.ContainsExclusion(GetText(cancellationToken), cancellationToken))
            {
                return _fragments.Select(fragment => new ResultGroup(fragment));
            }

            return [this];
        }

        public SearchResult Build(double best, CancellationToken cancellationToken)
        {
            var firstFragment = _fragments[0].Fragment;
            long start = firstFragment.Location.CharStart;
            var section = firstFragment.SectionPath;
            var location = firstFragment.Location;
            string text = GetText(cancellationToken);
            if (_fragments.Count > 1)
            {
                foreach (var ranked in _fragments.Skip(1))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fragment = ranked.Fragment;
                    section = new SectionPath([.. section.Headings.Zip(fragment.SectionPath.Headings)
                        .TakeWhile(pair => StringComparer.Ordinal.Equals(pair.First, pair.Second))
                        .Select(pair => pair.First)]);
                }

                var locations = _fragments.Select(fragment => fragment.Fragment.Location).ToArray();
                int? paragraph = location.ParagraphIndex;
                location = new SourceLocation(start, locations.Max(item => item.CharEnd),
                    locations.Min(item => item.PageStart), locations.Max(item => item.PageEnd),
                    locations.Min(item => item.LineStart), locations.Max(item => item.LineEnd),
                    locations.All(item => item.ParagraphIndex == paragraph) ? paragraph : null,
                    [.. locations.SelectMany(item => item.Regions).Distinct()]);
            }

            ConceptHit[] hits = [.. _fragments.SelectMany(fragment =>
            {
                int shift = checked((int)(fragment.Fragment.Location.CharStart - start));
                return fragment.Hits.Select(hit => new ConceptHit(hit.ConceptIndex,
                    new TextRange(hit.Range.Start + shift, hit.Range.End + shift)));
            }).Distinct().OrderBy(hit => hit.Range.Start).ThenBy(hit => hit.Range.End)];

            var concepts = Winner.Concepts;
            var explanation = Winner.Explanation;
            double coverage = Winner.Coverage;
            if (_fragments.Count == 2)
            {
                var other = ReferenceEquals(Winner, _fragments[0]) ? _fragments[1] : _fragments[0];
                concepts = [.. concepts.Concat(other.Concepts)
                    .OrderByDescending(concept => concept.MatchWeight).ThenBy(concept => concept.Match.Kind)
                    .DistinctBy(concept => concept.Match.ConceptIndex).OrderBy(concept => concept.Match.ConceptIndex)];
                coverage = concepts.Sum(concept => concept.Coverage);
                // The group keeps the winner's score and reports the coverage of the union.
                explanation = explanation with { CoverageContribution = concepts.Sum(concept => concept.Match.Contribution) };
            }

            explanation = explanation with { ConceptMatches = [.. concepts.Select(concept => concept.Match)] };

            return new SearchResult([.. _fragments.Select(fragment => fragment.Fragment.FragmentId)], text,
                SelectSnippet(text, hits, cancellationToken),
                MergeHighlights([.. hits.Select(hit => hit.Range).Distinct()]), location, section, Winner.Score,
                GetTier(Winner.Score, coverage, best), explanation);
        }

        private string GetText(CancellationToken cancellationToken)
        {
            if (_text is not null)
            {
                return _text;
            }

            var firstFragment = _fragments[0].Fragment;
            if (_fragments.Count == 1)
            {
                return firstFragment.Text;
            }

            var text = new StringBuilder(firstFragment.Text);
            long end = firstFragment.Location.CharEnd;
            foreach (var ranked in _fragments.Skip(1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fragment = ranked.Fragment;
                if (fragment.Location.CharEnd > end)
                {
                    text.Append(fragment.Text.AsSpan(checked((int)(end - fragment.Location.CharStart))));
                    end = fragment.Location.CharEnd;
                }
            }

            return _text = text.ToString();
        }
    }
}
