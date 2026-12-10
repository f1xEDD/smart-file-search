using System.Collections.Immutable;
using System.Text;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Text;

namespace SmartFileSearch.Search.Ranking;

internal static class ResultAssembler
{
    public static ImmutableArray<SearchResult> Assemble(List<RankedFragment> relevant, FragmentMatcher matcher,
        double dedupOverlap, int maxResults, CancellationToken cancellationToken)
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
            if (groups.Count == 0 || !groups[^1].TryAppend(fragment))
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

        double best = groups.Max(group => group.Winner.Score);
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

    private static TextRange SelectSnippet(string text, TextRange[] hits, CancellationToken cancellationToken)
    {
        var sentences = SentenceSplitter.Split(text).ToArray();
        if (sentences.Length == 0)
        {
            return new TextRange(0, text.Length);
        }

        int bestStart = sentences[0].Start.Value;
        int bestEnd = sentences[0].End.Value;
        int bestCount = 0;
        int firstHit = 0;
        for (int i = 0; i < sentences.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int start = sentences[i].Start.Value;
            while (firstHit < hits.Length && hits[firstHit].Start < start)
            {
                firstHit++;
            }

            for (int j = i; j < Math.Min(sentences.Length, i + 3); j++)
            {
                int end = sentences[j].End.Value;
                int count = 0;
                for (int hit = firstHit; hit < hits.Length && hits[hit].Start < end; hit++)
                {
                    count += hits[hit].End <= end ? 1 : 0;
                }

                long density = (long)count * (bestEnd - bestStart);
                long bestDensity = (long)bestCount * (end - start);
                if (density > bestDensity || (density == bestDensity && count > bestCount))
                {
                    (bestStart, bestEnd, bestCount) = (start, end, count);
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

        public bool TryAppend(RankedFragment next)
        {
            var previous = _fragments[^1].Fragment;
            if (previous.NextId != next.Fragment.FragmentId ||
                next.Fragment.Location.CharStart > previous.Location.CharEnd ||
                next.Fragment.Location.CharStart < previous.Location.CharStart)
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

            TextRange[] hits = [.. _fragments.SelectMany(fragment =>
            {
                int shift = checked((int)(fragment.Fragment.Location.CharStart - start));
                return fragment.Highlights.Select(hit => new TextRange(hit.Start + shift, hit.End + shift));
            }).Distinct().OrderBy(hit => hit.Start).ThenBy(hit => hit.End)];

            return new SearchResult([.. _fragments.Select(fragment => fragment.Fragment.FragmentId)], text,
                SelectSnippet(text, hits, cancellationToken), MergeHighlights(hits), location, section, Winner.Score,
                GetTier(Winner.Score, Winner.Coverage, best), Winner.Explanation);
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
