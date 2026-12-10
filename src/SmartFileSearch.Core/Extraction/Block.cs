namespace SmartFileSearch.Core.Extraction;

/// <summary>A structural unit of extracted text.</summary>
/// <remarks>
/// The canonical document text joins block texts in emission order with a single <c>\n</c>.
/// The first block starts at zero and each subsequent block starts at the previous block's
/// <see cref="SourceLocation.CharEnd"/> plus one. The extractor performs PDF de-hyphenation and
/// whitespace normalization before emission. Analyzers preserve offsets into that canonical text.
/// Use the constructor to change text length and location together, or to change kind and heading level together.
/// </remarks>
public sealed record Block
{
    private readonly BlockKind _kind;
    private readonly string _text;
    private readonly SourceLocation _location;
    private readonly int? _headingLevel;

    /// <summary>Creates a block. A positive heading level is required only for headings.</summary>
    public Block(BlockKind kind, string text, SourceLocation location, SectionPath sectionPath, int? headingLevel = null)
    {
        _headingLevel = ValidateHeadingLevel(kind, headingLevel, nameof(headingLevel));
        _kind = kind;
        ArgumentNullException.ThrowIfNull(text);
        _location = ValidateLocation(location, text, nameof(location));
        _text = text;
        SectionPath = sectionPath;
    }

    /// <summary>The structural role of the block.</summary>
    public BlockKind Kind
    {
        get => _kind;
        init
        {
            ValidateHeadingLevel(value, _headingLevel, nameof(Kind));
            _kind = value;
        }
    }

    /// <summary>The extracted text.</summary>
    public string Text
    {
        get => _text;
        init
        {
            ArgumentNullException.ThrowIfNull(value, nameof(Text));
            ValidateLocation(_location, value, nameof(Text));
            _text = value;
        }
    }

    /// <summary>The coordinates of the extracted text.</summary>
    public SourceLocation Location
    {
        get => _location;
        init => _location = ValidateLocation(value, _text, nameof(Location));
    }

    /// <summary>The path of enclosing headings. For a heading block, this excludes the heading itself.</summary>
    public SectionPath SectionPath { get; init; }

    /// <summary>The one-based level of a heading.</summary>
    public int? HeadingLevel
    {
        get => _headingLevel;
        init => _headingLevel = ValidateHeadingLevel(_kind, value, nameof(HeadingLevel));
    }

    private static int? ValidateHeadingLevel(BlockKind kind, int? headingLevel, string parameterName)
    {
        if (kind == BlockKind.Heading ? headingLevel is null or < 1 : headingLevel.HasValue)
        {
            throw new ArgumentOutOfRangeException(parameterName);
        }

        return headingLevel;
    }

    private static SourceLocation ValidateLocation(SourceLocation location, string text, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(location, parameterName);
        if (location.CharEnd - location.CharStart != text.Length)
        {
            throw new ArgumentException("The block's source range must equal its UTF-16 text length.", parameterName);
        }

        return location;
    }
}
