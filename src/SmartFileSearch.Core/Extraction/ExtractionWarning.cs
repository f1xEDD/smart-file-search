using System.Collections.Immutable;

namespace SmartFileSearch.Core.Extraction;

/// <summary>Describes a recoverable extraction issue.</summary>
/// <param name="Code">The code used to select a localized warning.</param>
/// <param name="Pages">One-based page numbers affected by the issue, or an empty array.</param>
/// <param name="Value">The numeric argument for the warning, when applicable.</param>
public sealed record ExtractionWarning(
    ExtractionWarningCode Code,
    ImmutableArray<int> Pages,
    long? Value)
{
    /// <summary>One-based page numbers affected by the issue.</summary>
    public ImmutableArray<int> Pages
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Pages.IsDefault ? [] : Pages;
}
