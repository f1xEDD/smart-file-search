extern alias OpenXml;

using OpenXml::DocumentFormat.OpenXml.Wordprocessing;

namespace SmartFileSearch.DocumentProcessing.Docx;

internal sealed class DocxParagraphStyles
{
    private readonly Dictionary<string, Style> _styles = new(StringComparer.Ordinal);
    private readonly string? _defaultStyleId;

    public DocxParagraphStyles(Styles? styles)
    {
        foreach (var style in styles?.Elements<Style>() ?? [])
        {
            if (style.StyleId?.Value is { } id && _styles.TryAdd(id, style) &&
                style.Type?.Value == StyleValues.Paragraph && style.Default?.Value == true)
            {
                _defaultStyleId ??= id;
            }
        }
    }

    public (int? Heading, bool Toc, string? StyleId, int? NumberId, int? Level) Resolve(string? styleId, int? outline)
    {
        styleId ??= _defaultStyleId;
        int? namedHeading = null;
        int? numberId = null;
        int? level = null;
        bool toc = false;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (string? id = styleId;
            id is not null && visited.Add(id) && _styles.TryGetValue(id, out var style) &&
            style.Type?.Value == StyleValues.Paragraph; id = style.BasedOn?.Val?.Value)
        {
            var properties = style.StyleParagraphProperties;
            outline ??= properties?.OutlineLevel?.Val?.Value;
            numberId ??= properties?.NumberingProperties?.NumberingId?.Val?.Value;
            level ??= properties?.NumberingProperties?.NumberingLevelReference?.Val?.Value;
            string name = style.StyleName?.Val?.Value?.Trim() ?? "";
            namedHeading ??= name.Equals("title", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("название", StringComparison.OrdinalIgnoreCase)
                ? 1 : NamedLevel(name, "heading ") ?? NamedLevel(name, "заголовок ");
            toc |= NamedLevel(name, "toc ") is not null || NamedLevel(name, "оглавление ") is not null;
        }

        return (outline is >= 0 and <= 8 ? outline + 1 : namedHeading, toc, styleId, numberId, level);
    }

    private static int? NamedLevel(string name, string prefix) =>
        name.Length == prefix.Length + 1 && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        name[^1] is >= '1' and <= '9' ? name[^1] - '0' : null;
}
