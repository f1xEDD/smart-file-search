using System.Text;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.DocumentProcessing.Pdf;

namespace SmartFileSearch.DocumentProcessing.Text;

internal sealed class CanonicalBlocks
{
    private readonly List<(int Level, string Text)> _headings = [];
    private long _offset;

    public Block Add(BlockKind kind, string text, int? lineStart = null, int? lineEnd = null,
        int? paragraphIndex = null, int? headingLevel = null)
    {
        if (headingLevel is { } level)
        {
            while (_headings.Count > 0 && _headings[^1].Level >= level)
            {
                _headings.RemoveAt(_headings.Count - 1);
            }

            if (PdfOutline.IsNumberedSection(text))
            {
                while (_headings.Count > 0 && !PdfOutline.IsNumberedSection(_headings[^1].Text))
                {
                    _headings.RemoveAt(_headings.Count - 1);
                }
            }
        }

        var section = new SectionPath([.. _headings.Select(heading => heading.Text)]);
        var location = new SourceLocation(_offset, _offset + text.Length, lineStart: lineStart, lineEnd: lineEnd,
            paragraphIndex: paragraphIndex);
        _offset = location.CharEnd + 1;
        if (headingLevel is { } newLevel)
        {
            _headings.Add((newLevel, text));
        }

        return new Block(kind, text, location, section, headingLevel);
    }

    public static char? NormalizeChar(char value) => value switch
    {
        '\t' => ' ',
        '\n' or '\r' => '\n',
        '\u00AD' => null,
        '\u2011' => '-',
        _ => char.IsControl(value) ? null : value
    };

    public static string Normalize(string text)
    {
        var result = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                continue;
            }

            if (NormalizeChar(text[i]) is { } value)
            {
                result.Append(value);
            }
        }

        return result.ToString();
    }
}
