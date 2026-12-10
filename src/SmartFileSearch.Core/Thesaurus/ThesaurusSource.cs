using System.Collections.Immutable;

namespace SmartFileSearch.Core.Thesaurus;

/// <summary>Provides metadata and contents for a loaded dictionary layer.</summary>
/// <param name="SchemaVersion">The version of the dictionary schema.</param>
/// <param name="Name">The dictionary display name.</param>
/// <param name="Description">The optional dictionary description.</param>
/// <param name="FilePath">The local path, if the dictionary came from a file.</param>
/// <param name="IsEnabled">Whether to use this dictionary during query expansion.</param>
/// <param name="Relations">The loaded relations in source order.</param>
/// <param name="NegationMarkers">The loaded negation markers grouped by language.</param>
public sealed record ThesaurusSource(
    int SchemaVersion,
    string Name,
    string? Description,
    string? FilePath,
    bool IsEnabled,
    ImmutableArray<ThesaurusRelation> Relations,
    ImmutableArray<NegationMarkers> NegationMarkers)
{
    /// <summary>The loaded relations in source order.</summary>
    public ImmutableArray<ThesaurusRelation> Relations
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Relations.IsDefault ? [] : Relations;

    /// <summary>The loaded negation markers grouped by language.</summary>
    public ImmutableArray<NegationMarkers> NegationMarkers
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = NegationMarkers.IsDefault ? [] : NegationMarkers;
}
