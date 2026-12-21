using System.Collections.Immutable;
using SmartFileSearch.Core.Extraction;

namespace SmartFileSearch.Core.Search;

/// <summary>An excerpt and its relevance information.</summary>
/// <param name="FragmentIds">The contributing fragment ordinals in source order.</param>
/// <param name="Text">The full original text of the result.</param>
/// <param name="SnippetRange">A preview range within the full result text.</param>
/// <param name="Highlights">Sorted, non-overlapping highlight ranges within the full result text.</param>
/// <param name="Location">The source range covered by this result.</param>
/// <param name="SectionPath">The enclosing headings.</param>
/// <param name="Score">The internal score used for ranking.</param>
/// <param name="RelevanceTier">The display tier for relevance.</param>
/// <param name="Explanation">The structured evidence for relevance.</param>
public sealed record SearchResult(
    ImmutableArray<int> FragmentIds,
    string Text,
    TextRange SnippetRange,
    ImmutableArray<TextRange> Highlights,
    SourceLocation Location,
    SectionPath SectionPath,
    double Score,
    RelevanceTier RelevanceTier,
    MatchExplanation Explanation)
{
    /// <summary>Whether this result was retrieved through semantic similarity alone.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SemanticOnly { get; init; }

    /// <summary>The contributing fragment ordinals in source order.</summary>
    public ImmutableArray<int> FragmentIds
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = FragmentIds.IsDefault ? [] : FragmentIds;

    /// <summary>The full original text to which the snippet and highlight ranges refer.</summary>
    public string Text
    {
        get;
        init
        {
            ArgumentNullException.ThrowIfNull(value, nameof(Text));
            ValidateSnippetRange(SnippetRange, value, nameof(Text));
            ValidateHighlights(Highlights, value, nameof(Text));
            field = value;
        }
    } = Text ?? throw new ArgumentNullException(nameof(Text));

    /// <summary>The half-open UTF-16 range of the preview within <see cref="Text"/>.</summary>
    public TextRange SnippetRange
    {
        get;
        init => field = ValidateSnippetRange(value, Text, nameof(SnippetRange));
    } = ValidateSnippetRange(SnippetRange, Text, nameof(SnippetRange));

    /// <summary>Half-open UTF-16 ranges sorted by start, with no overlaps, within <see cref="Text"/>.</summary>
    public ImmutableArray<TextRange> Highlights
    {
        get;
        init => field = ValidateHighlights(value, Text, nameof(Highlights));
    } = ValidateHighlights(Highlights, Text, nameof(Highlights));

    private static TextRange ValidateSnippetRange(TextRange range, string text, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(range, parameterName);
        if (range.End > text.Length)
        {
            throw new ArgumentException("The snippet range must be within the result text.", parameterName);
        }

        return range;
    }

    private static ImmutableArray<TextRange> ValidateHighlights(
        ImmutableArray<TextRange> highlights, string text, string parameterName)
    {
        if (highlights.IsDefault)
        {
            return [];
        }

        int previousEnd = 0;
        foreach (TextRange highlight in highlights)
        {
            if (highlight is null || highlight.Start < previousEnd || highlight.End > text.Length)
            {
                throw new ArgumentException("Highlights must be sorted, non-overlapping, and within the result text.", parameterName);
            }

            previousEnd = highlight.End;
        }

        return highlights;
    }
}
