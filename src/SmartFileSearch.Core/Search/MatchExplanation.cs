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
    /// <summary>One-based rank before fusion, absent for a semantic-only result.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? LexicalRank { get; init; }

    /// <summary>One-based rank of the closest fragment in the semantic candidates.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? SemanticRank { get; init; }

    /// <summary>The cosine similarity of the highest-ranked matching vector, when available.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public float? SemanticSimilarity { get; init; }

    /// <summary>The matching concepts in query order.</summary>
    public ImmutableArray<ConceptMatch> ConceptMatches
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = ConceptMatches.IsDefault ? [] : ConceptMatches;
}
