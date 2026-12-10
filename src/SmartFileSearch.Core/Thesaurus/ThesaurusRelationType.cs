namespace SmartFileSearch.Core.Thesaurus;

/// <summary>Identifies a relationship between thesaurus terms.</summary>
public enum ThesaurusRelationType
{
    /// <summary>The terms have equivalent meanings.</summary>
    Synonym,

    /// <summary>The terms are associated.</summary>
    Related,

    /// <summary>The terms are abbreviated and expanded forms.</summary>
    Abbreviation,

    /// <summary>The terms have equivalent meanings in different languages.</summary>
    Translation
}
