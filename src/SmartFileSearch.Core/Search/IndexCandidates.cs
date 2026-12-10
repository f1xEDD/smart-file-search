using System.Collections.Immutable;

namespace SmartFileSearch.Core.Search;

/// <summary>Provides candidates and document-specific statistics for rescoring.</summary>
/// <param name="Candidates">The candidates in initial score order.</param>
/// <param name="ConceptIdfWeights">Inverse document frequency weights in parsed query concept order.</param>
public sealed record IndexCandidates(ImmutableArray<IndexCandidate> Candidates, ImmutableArray<double> ConceptIdfWeights)
{
    /// <summary>The candidates in initial score order.</summary>
    public ImmutableArray<IndexCandidate> Candidates
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Candidates.IsDefault ? [] : Candidates;

    /// <summary>One finite, positive IDF weight per <see cref="ParsedQuery.Concepts"/> entry, in the same order.</summary>
    /// <remarks>
    /// Each value is the maximum IDF over that concept's <see cref="MatchKind.Exact"/> and
    /// <see cref="MatchKind.Morphological"/> expansions. An expansion with document frequency
    /// zero uses the finite fallback IDF of an expansion with document frequency one.
    /// </remarks>
    public ImmutableArray<double> ConceptIdfWeights
    {
        get;
        init => field = ValidateWeights(value, nameof(ConceptIdfWeights));
    } = ValidateWeights(ConceptIdfWeights, nameof(ConceptIdfWeights));

    private static ImmutableArray<double> ValidateWeights(ImmutableArray<double> weights, string parameterName)
    {
        if (weights.IsDefault)
        {
            return [];
        }

        foreach (double weight in weights)
        {
            if (!double.IsFinite(weight) || weight <= 0)
            {
                throw new ArgumentOutOfRangeException(parameterName, weight, "IDF weights must be finite and positive.");
            }
        }

        return weights;
    }
}
