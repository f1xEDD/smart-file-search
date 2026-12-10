using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Core.Options;

/// <summary>Configures query expansion, candidate selection, and result filtering.</summary>
public sealed class SearchOptions
{
    /// <summary>The BM25 term frequency saturation parameter.</summary>
    public double Bm25K1 { get; set; } = 1.2;

    /// <summary>The BM25 length normalization parameter.</summary>
    public double Bm25B { get; set; } = 0.75;

    /// <summary>Maximum number of candidates to retrieve from the index.</summary>
    public int CandidateCount { get; set; } = 200;

    /// <summary>Maximum number of expansions per concept.</summary>
    public int MaxExpansionsPerConcept { get; set; } = 8;

    /// <summary>Maximum number of expansions per query.</summary>
    public int MaxExpansionsPerQuery { get; set; } = 64;

    /// <summary>Maximum number of concepts per query.</summary>
    public int MaxConcepts { get; set; } = 64;

    /// <summary>Weight for exact matches.</summary>
    public double ExactWeight { get; set; } = 1.0;

    /// <summary>Weight for morphological matches.</summary>
    public double MorphologicalWeight { get; set; } = 0.9;

    /// <summary>Weight for synonym matches.</summary>
    public double SynonymWeight { get; set; } = 0.8;

    /// <summary>Weight for abbreviation matches.</summary>
    public double AbbreviationWeight { get; set; } = 0.8;

    /// <summary>Weight for translation matches.</summary>
    public double TranslationWeight { get; set; } = 0.75;

    /// <summary>Weight for typo matches.</summary>
    public double TypoWeight { get; set; } = 0.6;

    /// <summary>Weight for related matches.</summary>
    public double RelatedWeight { get; set; } = 0.5;

    /// <summary>Weight for partial matches.</summary>
    public double PartialWeight { get; set; } = 0.3;

    /// <summary>Minimum coverage at low sensitivity.</summary>
    public double LowCoverageThreshold { get; set; } = 0.34;

    /// <summary>Minimum coverage at medium sensitivity.</summary>
    public double MediumCoverageThreshold { get; set; } = 0.5;

    /// <summary>Minimum coverage at high sensitivity.</summary>
    public double HighCoverageThreshold { get; set; } = 0.67;

    /// <summary>Overlap above which duplicate fragments are collapsed.</summary>
    public double DedupOverlap { get; set; } = 0.5;

    /// <summary>The feature weights for rescoring candidates.</summary>
    public RankingOptions Ranking { get; set; } = new();

    /// <summary>The spelling correction options.</summary>
    public TypoOptions Typo { get; set; } = new();

    /// <summary>Returns the configured match weight. Literal phrases share the exact weight.</summary>
    public double GetMatchWeight(MatchKind kind) => kind switch
    {
        MatchKind.Exact or MatchKind.Phrase => ExactWeight,
        MatchKind.Morphological => MorphologicalWeight,
        MatchKind.Synonym => SynonymWeight,
        MatchKind.Abbreviation => AbbreviationWeight,
        MatchKind.Translation => TranslationWeight,
        MatchKind.Typo => TypoWeight,
        MatchKind.Related => RelatedWeight,
        MatchKind.Partial => PartialWeight,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>Returns validation errors for invalid search or nested options.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!double.IsFinite(Bm25K1) || Bm25K1 < 0)
        {
            errors.Add("Bm25K1 must be finite and nonnegative.");
        }

        if (CandidateCount <= 0)
        {
            errors.Add("CandidateCount must be positive.");
        }

        if (MaxConcepts <= 0)
        {
            errors.Add("MaxConcepts must be positive.");
        }

        if (MaxExpansionsPerConcept <= 0 || MaxExpansionsPerConcept > MaxExpansionsPerQuery)
        {
            errors.Add("Expansion limits must satisfy 0 < MaxExpansionsPerConcept <= MaxExpansionsPerQuery.");
        }

        OptionValidation.CheckUnitInterval(Bm25B, nameof(Bm25B), errors);
        OptionValidation.CheckUnitInterval(ExactWeight, nameof(ExactWeight), errors);
        OptionValidation.CheckUnitInterval(MorphologicalWeight, nameof(MorphologicalWeight), errors);
        OptionValidation.CheckUnitInterval(SynonymWeight, nameof(SynonymWeight), errors);
        OptionValidation.CheckUnitInterval(AbbreviationWeight, nameof(AbbreviationWeight), errors);
        OptionValidation.CheckUnitInterval(TranslationWeight, nameof(TranslationWeight), errors);
        OptionValidation.CheckUnitInterval(TypoWeight, nameof(TypoWeight), errors);
        OptionValidation.CheckUnitInterval(RelatedWeight, nameof(RelatedWeight), errors);
        OptionValidation.CheckUnitInterval(PartialWeight, nameof(PartialWeight), errors);
        OptionValidation.CheckUnitInterval(LowCoverageThreshold, nameof(LowCoverageThreshold), errors);
        OptionValidation.CheckUnitInterval(MediumCoverageThreshold, nameof(MediumCoverageThreshold), errors);
        OptionValidation.CheckUnitInterval(HighCoverageThreshold, nameof(HighCoverageThreshold), errors);
        OptionValidation.CheckUnitInterval(DedupOverlap, nameof(DedupOverlap), errors);

        if (LowCoverageThreshold > MediumCoverageThreshold || MediumCoverageThreshold > HighCoverageThreshold)
        {
            errors.Add("Coverage thresholds must be ordered from low to high.");
        }

        errors.AddRange(Ranking?.Validate() ?? ["Ranking options are required."]);
        errors.AddRange(Typo?.Validate() ?? ["Typo options are required."]);
        return errors;
    }
}
