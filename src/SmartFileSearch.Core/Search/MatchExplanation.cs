using System.Collections.Immutable;

namespace SmartFileSearch.Core.Search;

/// <summary>Contains structured evidence for localizing a result explanation.</summary>
/// <param name="ConceptMatches">The matching concepts in query order.</param>
/// <param name="Bm25Contribution">The weighted BM25 contribution.</param>
/// <param name="CoverageContribution">The weighted concept coverage contribution.</param>
/// <param name="PhraseContribution">The weighted phrase contribution.</param>
/// <param name="ProximityContribution">The weighted proximity contribution.</param>
/// <param name="HeadingContribution">The weighted heading contribution.</param>
/// <param name="TypoPenalty">The positive amount deducted for typo matches.</param>
/// <param name="NegationConsidered">Whether natural negation contributed to relevance.</param>
/// <param name="NegationContribution">The weighted bonus for matching natural negation.</param>
public sealed record MatchExplanation(
    ImmutableArray<ConceptMatch> ConceptMatches,
    double Bm25Contribution,
    double CoverageContribution,
    double PhraseContribution,
    double ProximityContribution,
    double HeadingContribution,
    double TypoPenalty,
    bool NegationConsidered,
    double NegationContribution)
{
    /// <summary>The matching concepts in query order.</summary>
    public ImmutableArray<ConceptMatch> ConceptMatches
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = ConceptMatches.IsDefault ? [] : ConceptMatches;
}
