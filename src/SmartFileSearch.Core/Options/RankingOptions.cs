namespace SmartFileSearch.Core.Options;

/// <summary>Configures the weights used for rescoring candidates.</summary>
public sealed class RankingOptions
{
    /// <summary>Weight of the normalized BM25 score.</summary>
    public double Bm25Weight { get; set; } = 0.35;

    /// <summary>Weight of concept coverage.</summary>
    public double CoverageWeight { get; set; } = 0.35;

    /// <summary>Scales the coverage denominator's IDF for a concept absent from the indexed document.</summary>
    public double UnmatchedConceptWeight { get; set; } = 0.83;

    /// <summary>Weight of phrase matches.</summary>
    public double PhraseWeight { get; set; } = 0.10;

    /// <summary>Weight of proximity.</summary>
    public double ProximityWeight { get; set; } = 0.10;

    /// <summary>Weight of heading matches.</summary>
    public double HeadingWeight { get; set; } = 0.05;

    /// <summary>Penalty weight per typo match.</summary>
    public double TypoPenaltyWeight { get; set; } = 0.05;

    /// <summary>Bonus weight for a natural negation marker near a matching term.</summary>
    public double NegationBonusWeight { get; set; } = 0.05;

    /// <summary>The maximum token distance from a negation marker to a matching term.</summary>
    public int NegationWindowTokens { get; set; } = 3;

    /// <summary>Returns validation errors for invalid weights or a nonpositive negation window.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        OptionValidation.CheckUnitInterval(Bm25Weight, nameof(Bm25Weight), errors);
        OptionValidation.CheckUnitInterval(CoverageWeight, nameof(CoverageWeight), errors);
        OptionValidation.CheckUnitInterval(UnmatchedConceptWeight, nameof(UnmatchedConceptWeight), errors);
        OptionValidation.CheckUnitInterval(PhraseWeight, nameof(PhraseWeight), errors);
        OptionValidation.CheckUnitInterval(ProximityWeight, nameof(ProximityWeight), errors);
        OptionValidation.CheckUnitInterval(HeadingWeight, nameof(HeadingWeight), errors);
        OptionValidation.CheckUnitInterval(TypoPenaltyWeight, nameof(TypoPenaltyWeight), errors);
        OptionValidation.CheckUnitInterval(NegationBonusWeight, nameof(NegationBonusWeight), errors);

        if (NegationWindowTokens <= 0)
        {
            errors.Add("NegationWindowTokens must be positive.");
        }

        return errors;
    }
}
