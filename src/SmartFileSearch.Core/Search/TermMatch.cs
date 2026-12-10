namespace SmartFileSearch.Core.Search;

/// <summary>Records an occurrence of a query expansion in a candidate fragment.</summary>
/// <param name="ConceptIndex">The zero-based index in <see cref="ParsedQuery.Concepts"/>.</param>
/// <param name="Expansion">The query expansion matched by the occurrence.</param>
/// <param name="TokenPosition">The zero-based analyzer token position in the fragment.</param>
/// <param name="Offsets">The UTF-16 range relative to <see cref="Fragments.Fragment.Text"/>.</param>
/// <param name="InHeading">Whether the occurrence is within a heading.</param>
public sealed record TermMatch(
    int ConceptIndex, QueryExpansion Expansion, int TokenPosition, TextRange Offsets, bool InHeading);
