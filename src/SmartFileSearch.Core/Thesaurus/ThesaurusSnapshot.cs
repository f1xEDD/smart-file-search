using System.Collections.Immutable;

namespace SmartFileSearch.Core.Thesaurus;

/// <summary>Contains the dictionaries and resolved negation data used for one query.</summary>
/// <param name="Sources">Dictionary layers in ascending precedence order, including their enabled state.</param>
/// <param name="Diagnostics">Issues found while loading the dictionary layers.</param>
/// <param name="NegationMarkers">The merged markers across languages, with no language filter.</param>
public sealed record ThesaurusSnapshot(
    ImmutableArray<ThesaurusSource> Sources,
    ImmutableArray<ThesaurusDiagnostic> Diagnostics,
    NegationMarkers NegationMarkers)
{
    /// <summary>Dictionary layers in ascending precedence order, including their enabled state.</summary>
    public ImmutableArray<ThesaurusSource> Sources
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Sources.IsDefault ? [] : Sources;

    /// <summary>Issues found while loading the dictionary layers.</summary>
    public ImmutableArray<ThesaurusDiagnostic> Diagnostics
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Diagnostics.IsDefault ? [] : Diagnostics;
}
