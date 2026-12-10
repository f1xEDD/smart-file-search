using System.Collections.Immutable;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Search.Query;

namespace SmartFileSearch.Search.Ranking;

internal sealed class FragmentRanker(SearchOptions options)
{
    public ImmutableArray<SearchResult> Rank(QueryCandidateSelection selection, SearchQuery query,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (selection.Candidates.Candidates.IsEmpty)
        {
            return [];
        }

        double threshold = query.Sensitivity switch
        {
            SearchSensitivity.Low => options.LowCoverageThreshold,
            SearchSensitivity.Medium => options.MediumCoverageThreshold,
            SearchSensitivity.High => options.HighCoverageThreshold,
            _ => throw new ArgumentOutOfRangeException(nameof(query), query.Sensitivity, "Unknown search sensitivity.")
        };
        var candidates = selection.Candidates.Candidates;
        double maxBm25 = candidates.Max(candidate => candidate.Bm25Score);
        using var matcher = new FragmentMatcher(selection.Query, selection.NegationMarkers, cancellationToken);
        var ranked = new RankedFragment?[candidates.Length];
        int workers = Math.Min(Environment.ProcessorCount, 8);
        if (candidates.Length >= 32 && workers > 1)
        {
            // Matching is independent across candidates. Writing by index preserves their input order.
            var parallelOptions = new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = workers
            };
            Parallel.For(0, candidates.Length, parallelOptions, index => ranked[index] = ScoreCandidate(candidates[index]));
        }
        else
        {
            for (int index = 0; index < candidates.Length; index++)
            {
                ranked[index] = ScoreCandidate(candidates[index]);
            }
        }

        return ResultAssembler.Assemble([.. ranked.OfType<RankedFragment>()], matcher, options.DedupOverlap, query.MaxResults,
            cancellationToken);

        RankedFragment? ScoreCandidate(IndexCandidate candidate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var evidence = matcher.Match(candidate.Fragment, selection.Query.Concepts.Length, cancellationToken);
            var context = new RankingContext(selection.Query, candidate, maxBm25 == 0 ? 0 : candidate.Bm25Score / maxBm25,
                selection.Candidates.ConceptIdfWeights, evidence.Matches, selection.NegationMarkers);
            var features = new RankingFeatures(evidence, options.Ranking.NegationWindowTokens);
            double coverage = features[RankingFeatureKind.Coverage].Evaluate(context, cancellationToken);
            return coverage >= threshold && context.Matches.Any(match =>
                match.Expansion.Kind is not (MatchKind.Related or MatchKind.Partial))
                ? Score(context, evidence, features, coverage, cancellationToken)
                : null;
        }
    }

    private RankedFragment Score(RankingContext context, MatchEvidence evidence, RankingFeatures features, double coverage,
        CancellationToken cancellationToken)
    {
        RankingOptions weights = options.Ranking;
        double bm25 = Weighted(RankingFeatureKind.Bm25, weights.Bm25Weight);
        double coverageContribution = coverage * weights.CoverageWeight;
        double phrase = Weighted(RankingFeatureKind.Phrase, weights.PhraseWeight);
        double proximity = Weighted(RankingFeatureKind.Proximity, weights.ProximityWeight);
        double heading = Weighted(RankingFeatureKind.Heading, weights.HeadingWeight);
        double negation = Weighted(RankingFeatureKind.Negation, weights.NegationBonusWeight);
        double typoPenalty = Weighted(RankingFeatureKind.TypoPenalty, weights.TypoPenaltyWeight);
        double score = bm25 + coverageContribution + phrase + proximity + heading + negation - typoPenalty;

        var concepts = ImmutableArray.CreateBuilder<ConceptMatch>();
        double totalIdf = context.ConceptIdfWeights.Sum();
        Fragment fragment = context.Candidate.Fragment;
        for (int i = 0; i < evidence.Best.Length; i++)
        {
            if (evidence.Best[i] is { } occurrence)
            {
                TermMatch match = occurrence.Match;
                var range = occurrence.SourceOffsets;
                string source = match.InHeading ? fragment.HeadingText : fragment.Text;
                double contribution = context.ConceptIdfWeights[i] * match.Expansion.Weight / totalIdf * weights.CoverageWeight;
                concepts.Add(new ConceptMatch(i, context.Query.Concepts[i].Original, source[range.Start..range.End],
                    match.Expansion.Kind, contribution));
            }
        }

        var explanation = new MatchExplanation(concepts.ToImmutable(), bm25, coverageContribution, phrase, proximity,
            heading, typoPenalty, context.Query.Concepts.Any(concept => concept.IsNegated), negation);
        ImmutableArray<TextRange> highlights = [.. context.Matches.Where(match => !match.InHeading)
            .Select(match => match.Offsets).Distinct()];
        return new RankedFragment(fragment, score, coverage, explanation, highlights);

        double Weighted(RankingFeatureKind kind, double weight) => features[kind].Evaluate(context, cancellationToken) * weight;
    }
}

internal sealed record RankedFragment(Fragment Fragment, double Score, double Coverage, MatchExplanation Explanation,
    ImmutableArray<TextRange> Highlights);
