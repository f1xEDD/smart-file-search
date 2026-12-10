namespace SmartFileSearch.Core.Thesaurus;

/// <summary>Classifies a thesaurus loading issue.</summary>
public enum ThesaurusDiagnosticCode
{
    /// <summary>The dictionary file could not be parsed.</summary>
    ParseError,

    /// <summary>The dictionary's schema version is unsupported.</summary>
    UnsupportedSchemaVersion,

    /// <summary>A source or target term is empty.</summary>
    EmptyTerm,

    /// <summary>The term duplicates an entry in the dictionary.</summary>
    DuplicateTerm,

    /// <summary>The relation has an invalid weight.</summary>
    InvalidWeight,

    /// <summary>The relation type is unrecognized.</summary>
    InvalidType,

    /// <summary>The relation direction is unrecognized.</summary>
    InvalidDirection
}
