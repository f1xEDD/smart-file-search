using System.Collections.Immutable;

namespace SmartFileSearch.Core.Thesaurus;

/// <summary>Contains natural negation markers.</summary>
/// <param name="Language">The source language code, or null for markers merged across languages.</param>
/// <param name="Markers">The markers in deterministic order.</param>
public sealed record NegationMarkers(
    string? Language,
    ImmutableArray<string> Markers)
{
    /// <summary>The configured or resolved markers in order.</summary>
    public ImmutableArray<string> Markers
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Markers.IsDefault ? [] : Markers;
}
