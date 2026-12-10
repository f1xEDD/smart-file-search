namespace SmartFileSearch.Core.Search;

/// <summary>Identifies the syntactic kind of a query concept.</summary>
public enum ConceptKind
{
    /// <summary>An ordinary search term.</summary>
    Term,

    /// <summary>A phrase recognized by the parser.</summary>
    Phrase,

    /// <summary>A technical identifier or number, which the typo stage skips.</summary>
    Identifier
}
