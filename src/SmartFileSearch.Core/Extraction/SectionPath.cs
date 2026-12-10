using System.Collections.Immutable;

namespace SmartFileSearch.Core.Extraction;

/// <summary>Identifies the enclosing sections in outermost-to-innermost order.</summary>
/// <param name="Headings">The heading text for each enclosing section.</param>
public sealed record SectionPath(
    ImmutableArray<string> Headings)
{
    /// <summary>The heading text for each enclosing section.</summary>
    public ImmutableArray<string> Headings
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Headings.IsDefault ? [] : Headings;
}
