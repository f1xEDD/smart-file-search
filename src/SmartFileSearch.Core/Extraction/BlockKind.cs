namespace SmartFileSearch.Core.Extraction;

/// <summary>Describes the structural role of an extracted block.</summary>
public enum BlockKind
{
    /// <summary>A section heading with a positive level.</summary>
    Heading,

    /// <summary>A text paragraph.</summary>
    Paragraph,

    /// <summary>A single row of a table.</summary>
    TableRow,

    /// <summary>An item in a list.</summary>
    ListItem,

    /// <summary>A block of preformatted code.</summary>
    CodeBlock
}
