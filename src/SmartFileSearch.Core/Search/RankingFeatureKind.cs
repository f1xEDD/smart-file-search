namespace SmartFileSearch.Core.Search;

/// <summary>Identifies a feature used to rescore search candidates.</summary>
public enum RankingFeatureKind
{
    /// <summary>The normalized BM25 score.</summary>
    Bm25,

    /// <summary>The weighted coverage of query concepts.</summary>
    Coverage,

    /// <summary>Evidence of phrase matches.</summary>
    Phrase,

    /// <summary>The closeness of matching concepts.</summary>
    Proximity,

    /// <summary>Evidence of matches within a heading.</summary>
    Heading,

    /// <summary>The count of matches obtained through typo correction.</summary>
    TypoPenalty,

    /// <summary>Evidence of a natural negation marker near a match for a negated concept.</summary>
    Negation
}
