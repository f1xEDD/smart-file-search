using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Search.Ranking;

internal sealed class RankingFeatures(MatchEvidence evidence, int negationWindow, double? coverageWeightTotal = null)
{
    public readonly record struct Feature(RankingFeatureKind Kind, RankingFeatures Features) : IRankingFeature
    {
        public double Evaluate(RankingContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Kind switch
            {
                RankingFeatureKind.Bm25 => context.NormalizedBm25,
                RankingFeatureKind.Coverage => Features.Coverage(context),
                RankingFeatureKind.Phrase => Features.Phrase(context, cancellationToken),
                RankingFeatureKind.Proximity => Features.Proximity(cancellationToken),
                RankingFeatureKind.Heading => Heading(context),
                RankingFeatureKind.Negation => Features.Negation(context, cancellationToken),
                RankingFeatureKind.TypoPenalty => Math.Min(4, Features._evidence.Best.Count(
                    occurrence => occurrence?.Match.Expansion.Kind == MatchKind.Typo)),
                _ => throw new InvalidOperationException($"Unknown ranking feature: {Kind}.")
            };
        }
    }

    public Feature this[RankingFeatureKind kind] => new(kind, this);

    private readonly MatchEvidence _evidence = evidence;

    private double Coverage(RankingContext context)
    {
        double weighted = 0;
        for (int i = 0; i < _evidence.Best.Length; i++)
        {
            if (_evidence.Best[i] is { } occurrence)
            {
                weighted += context.ConceptIdfWeights[i] * occurrence.Match.Expansion.Weight;
            }
        }

        return Fraction(weighted, coverageWeightTotal ?? context.ConceptIdfWeights.Sum());
    }

    private static double Heading(RankingContext context)
    {
        var matched = new bool[context.Query.Concepts.Length];
        foreach (var match in context.Matches)
        {
            matched[match.ConceptIndex] |= match.InHeading;
        }

        double weighted = 0;
        for (int i = 0; i < matched.Length; i++)
        {
            if (matched[i])
            {
                weighted += context.ConceptIdfWeights[i];
            }
        }

        return Fraction(weighted, context.ConceptIdfWeights.Sum());
    }

    private double Phrase(RankingContext context, CancellationToken cancellationToken)
    {
        if (_evidence.Occurrences.Any(occurrence =>
            IsOwnForm(occurrence.Match.Expansion.Kind) &&
            (context.Query.Concepts[occurrence.Match.ConceptIndex].Kind == ConceptKind.Phrase ||
             occurrence.EndPosition > occurrence.Match.TokenPosition)))
        {
            return 1;
        }

        int pairCount = context.Query.Concepts.Length - 1;
        if (pairCount <= 0)
        {
            return 0;
        }

        var eligible = _evidence.Occurrences.Where(occurrence =>
            IsOwnForm(occurrence.Match.Expansion.Kind) || occurrence.Match.Expansion.Kind == MatchKind.Typo);
        var starts = eligible.Select(occurrence =>
            (occurrence.Match.ConceptIndex, occurrence.Match.TokenPosition, occurrence.Match.InHeading)).ToHashSet();
        var found = new bool[pairCount];
        foreach (var occurrence in eligible)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int index = occurrence.Match.ConceptIndex;
            if (index < pairCount)
            {
                found[index] |= starts.Contains((index + 1, occurrence.EndPosition + 1, occurrence.Match.InHeading));
            }
        }

        return (double)found.Count(value => value) / pairCount;
    }

    private static bool IsOwnForm(MatchKind kind) => kind is MatchKind.Exact or MatchKind.Morphological or MatchKind.Phrase;

    public double AdjacentConcepts(RankingContext context, CancellationToken cancellationToken)
    {
        if (context.Query.Concepts.Length < 2)
        {
            return 0;
        }

        const int window = 3;
        const double headingBonus = 1;
        const double bodyBonus = 0.13;
        var eligible = _evidence.Occurrences.Where(occurrence =>
        {
            var concept = context.Query.Concepts[occurrence.Match.ConceptIndex];
            return concept.Kind == ConceptKind.Term && !concept.IsNegated && IsOwnForm(occurrence.Match.Expansion.Kind);
        }).ToArray();
        var byStart = eligible.ToLookup(occurrence =>
            (occurrence.Match.ConceptIndex, occurrence.Match.TokenPosition, occurrence.Match.InHeading));
        double bonus = 0;
        foreach (var right in eligible)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int pair = right.Match.ConceptIndex - 1;
            if (pair < 0)
            {
                continue;
            }

            for (int start = right.Match.TokenPosition - 1; start >= right.EndPosition - window + 1; start--)
            {
                if (byStart[(pair, start, right.Match.InHeading)].Any(left => left.EndPosition < right.Match.TokenPosition))
                {
                    if (right.Match.InHeading)
                    {
                        return headingBonus;
                    }

                    bonus = bodyBonus;
                    break;
                }
            }
        }

        return bonus;
    }

    private double Proximity(CancellationToken cancellationToken)
    {
        var body = _evidence.Occurrences.Where(occurrence => !occurrence.Match.InHeading);
        int matched = body.Select(occurrence => occurrence.Match.ConceptIndex).Distinct().Count();
        if (matched < 2)
        {
            return 0;
        }

        // Sweeping by end position, the latest start per concept maximizes the window's left edge.
        int[] latestStarts = new int[_evidence.Best.Length];
        Array.Fill(latestStarts, -1);
        int found = 0;
        int minimum = int.MaxValue;
        foreach (var occurrence in body.OrderBy(occurrence => occurrence.EndPosition))
        {
            cancellationToken.ThrowIfCancellationRequested();
            int index = occurrence.Match.ConceptIndex;
            found += latestStarts[index] == -1 ? 1 : 0;
            latestStarts[index] = Math.Max(latestStarts[index], occurrence.Match.TokenPosition);
            if (found == matched)
            {
                int left = latestStarts.Where(start => start >= 0).Min();
                minimum = Math.Min(minimum, occurrence.EndPosition - left + 1);
                if (minimum <= matched)
                {
                    return 1;
                }
            }
        }

        return (double)matched / minimum;
    }

    private double Negation(RankingContext context, CancellationToken cancellationToken)
    {
        int negated = context.Query.Concepts.Count(concept => concept.IsNegated);
        if (negated == 0)
        {
            return 0;
        }

        var found = new bool[context.Query.Concepts.Length];
        foreach (var occurrence in _evidence.Occurrences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = occurrence.Match;
            int index = match.ConceptIndex;
            if (!found[index] && context.Query.Concepts[index].IsNegated)
            {
                List<TokenSpan> markers = match.InHeading ? _evidence.HeadingMarkers : _evidence.BodyMarkers;
                found[index] = markers.Any(marker =>
                    Math.Max(marker.Start - occurrence.EndPosition, match.TokenPosition - marker.End) <= negationWindow);
            }
        }

        return (double)found.Count(value => value) / negated;
    }

    private static double Fraction(double numerator, double denominator) => denominator == 0 ? 0 : numerator / denominator;
}
