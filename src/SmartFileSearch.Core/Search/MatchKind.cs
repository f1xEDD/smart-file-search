namespace SmartFileSearch.Core.Search;

/// <summary>Identifies how a query concept matched.</summary>
public enum MatchKind
{
    /// <summary>A literal term match after normalization.</summary>
    Exact,

    /// <summary>A match through a stem or lemma.</summary>
    Morphological,

    /// <summary>A match of consecutive terms forming a phrase.</summary>
    Phrase,

    /// <summary>A dictionary synonym.</summary>
    Synonym,

    /// <summary>A dictionary abbreviation or expanded form.</summary>
    Abbreviation,

    /// <summary>A dictionary translation.</summary>
    Translation,

    /// <summary>A related dictionary term.</summary>
    Related,

    /// <summary>A match through spelling correction.</summary>
    Typo,

    /// <summary>A partial match through character n-grams.</summary>
    Partial
}
