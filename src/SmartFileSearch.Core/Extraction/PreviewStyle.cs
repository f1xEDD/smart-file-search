namespace SmartFileSearch.Core.Extraction;

/// <summary>Inline formatting in canonical UTF-16 block coordinates.</summary>
public sealed record PreviewRun(int Start, int End, bool Bold = false, bool Italic = false,
    bool Underline = false, bool Strike = false, string? Color = null, bool Code = false);

/// <summary>Optional presentation data. Image references are resolved locally only when visible.</summary>
public sealed record PreviewStyle(PreviewRun[] Runs, string? Alignment = null, int Indent = 0,
    string[]? Images = null, bool PageBreak = false, int[]? Spans = null, string? Marker = null, int[]? CellLengths = null);
