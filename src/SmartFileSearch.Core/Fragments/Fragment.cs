using SmartFileSearch.Core.Extraction;

namespace SmartFileSearch.Core.Fragments;

/// <summary>Represents an indexable excerpt of the original text.</summary>
/// <param name="FragmentId">The zero-based ordinal within the document.</param>
/// <param name="DocumentId">The identifier of the source document.</param>
/// <param name="Text">The original excerpt text.</param>
/// <param name="SectionPath">The section path, or the shared prefix for merged sections.</param>
/// <param name="HeadingText">Distinct covered section headings in source order, separated by newlines.</param>
/// <param name="Location">The source range of the excerpt.</param>
/// <param name="PrevId">The immediate previous fragment in document order, null only at the start.</param>
/// <param name="NextId">The immediate next fragment in document order, null only at the end.</param>
/// <param name="WordCount">The number of words in the excerpt.</param>
/// <remarks>Ranking in Search decides whether to merge adjacent fragments.</remarks>
public sealed record Fragment(
    int FragmentId,
    Guid DocumentId,
    string Text,
    SectionPath SectionPath,
    string HeadingText,
    SourceLocation Location,
    int? PrevId,
    int? NextId,
    int WordCount);
