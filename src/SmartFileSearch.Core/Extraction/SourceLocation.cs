using System.Collections.Immutable;

namespace SmartFileSearch.Core.Extraction;

/// <summary>Locates extracted text within its source document.</summary>
/// <remarks>
/// Character offsets are zero-based UTF-16 units with an exclusive end. They refer to canonical
/// extracted text formed by joining block texts in emission order with a single <c>\n</c>.
/// Each subsequent block starts one UTF-16 unit after the previous block's exclusive end.
/// Page and line spans require both endpoints or neither. Use the constructor to add or remove a span.
/// </remarks>
public sealed record SourceLocation
{
    private readonly long _charStart;
    private readonly long _charEnd;
    private readonly int? _pageStart;
    private readonly int? _pageEnd;
    private readonly int? _lineStart;
    private readonly int? _lineEnd;
    private readonly int? _paragraphIndex;

    /// <summary>Creates a location from a half-open character range and optional source coordinates.</summary>
    public SourceLocation(long charStart, long charEnd, int? pageStart = null, int? pageEnd = null,
        int? lineStart = null, int? lineEnd = null, int? paragraphIndex = null, ImmutableArray<PdfRegion> regions = default)
    {
        _charStart = ValidateCharStart(charStart, charEnd, nameof(charStart), nameof(charEnd));
        _charEnd = charEnd;
        ValidateSpan(pageStart, pageEnd, nameof(pageStart), nameof(pageEnd));
        ValidateSpan(lineStart, lineEnd, nameof(lineStart), nameof(lineEnd));

        _pageStart = pageStart;
        _pageEnd = pageEnd;
        _lineStart = lineStart;
        _lineEnd = lineEnd;
        _paragraphIndex = ValidateParagraphIndex(paragraphIndex, nameof(paragraphIndex));
        Regions = regions.IsDefault ? [] : regions;
    }

    /// <summary>The zero-based start UTF-16 offset in the extracted document text.</summary>
    public long CharStart
    {
        get => _charStart;
        init => _charStart = ValidateCharStart(value, _charEnd, nameof(CharStart), nameof(CharStart));
    }

    /// <summary>The exclusive end UTF-16 offset in the extracted document text.</summary>
    public long CharEnd
    {
        get => _charEnd;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, _charStart, nameof(CharEnd));
            _charEnd = value;
        }
    }

    /// <summary>The first one-based PDF page number.</summary>
    public int? PageStart
    {
        get => _pageStart;
        init
        {
            ValidateSpan(value, _pageEnd, nameof(PageStart), nameof(PageStart));
            _pageStart = value;
        }
    }

    /// <summary>The last one-based PDF page number.</summary>
    public int? PageEnd
    {
        get => _pageEnd;
        init
        {
            ValidateSpan(_pageStart, value, nameof(PageEnd), nameof(PageEnd));
            _pageEnd = value;
        }
    }

    /// <summary>The first one-based text or Markdown line number.</summary>
    public int? LineStart
    {
        get => _lineStart;
        init
        {
            ValidateSpan(value, _lineEnd, nameof(LineStart), nameof(LineStart));
            _lineStart = value;
        }
    }

    /// <summary>The last one-based text or Markdown line number.</summary>
    public int? LineEnd
    {
        get => _lineEnd;
        init
        {
            ValidateSpan(_lineStart, value, nameof(LineEnd), nameof(LineEnd));
            _lineEnd = value;
        }
    }

    /// <summary>The zero-based paragraph index.</summary>
    public int? ParagraphIndex
    {
        get => _paragraphIndex;
        init => _paragraphIndex = ValidateParagraphIndex(value, nameof(ParagraphIndex));
    }

    /// <summary>The PDF bounding boxes in reading order.</summary>
    public ImmutableArray<PdfRegion> Regions
    {
        get;
        init => field = value.IsDefault ? [] : value;
    }

    private static long ValidateCharStart(long start, long end, string startName, string endName)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start, startName);
        ArgumentOutOfRangeException.ThrowIfLessThan(end, start, endName);
        return start;
    }

    private static int? ValidateParagraphIndex(int? paragraphIndex, string parameterName) => paragraphIndex is < 0
        ? throw new ArgumentOutOfRangeException(parameterName)
        : paragraphIndex;

    private static void ValidateSpan(int? start, int? end, string startName, string endName)
    {
        if (start is < 1)
        {
            throw new ArgumentOutOfRangeException(startName);
        }

        if (end is < 1 || end < start)
        {
            throw new ArgumentOutOfRangeException(endName);
        }

        if (start.HasValue != end.HasValue)
        {
            throw new ArgumentException("A source span requires both endpoints or neither.", start.HasValue ? endName : startName);
        }
    }
}
