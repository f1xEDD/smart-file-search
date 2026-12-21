extern alias OpenXml;

using System.Globalization;
using System.Text;
using OpenXml::DocumentFormat.OpenXml;
using OpenXml::DocumentFormat.OpenXml.Packaging;
using OpenXml::DocumentFormat.OpenXml.Wordprocessing;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.DocumentProcessing.Text;
using WordText = OpenXml::DocumentFormat.OpenXml.Wordprocessing.Text;

namespace SmartFileSearch.DocumentProcessing.Docx;

internal sealed class DocxBodyReader(DocxParagraphStyles styles, DocxNumbering numbering, bool preview = false)
{
    private readonly Stack<ParagraphFrame> _paragraphs = new();
    private readonly Stack<RowFrame> _rows = new();
    private readonly Stack<FieldFrame> _fields = new();
    private readonly Stack<ChoiceFrame> _alternatives = new();
    private readonly Stack<int> _controls = new();
    private readonly Queue<Content> _completed = new();

    public IEnumerable<Content> Read(MainDocumentPart main, CancellationToken cancellationToken)
    {
        using var reader = OpenXmlReader.Create(main);
        bool bodySeen = false;
        bool inBody = false;
        for (bool readable = reader.Read(); readable;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Type element = reader.ElementType;
            if (reader.IsStartElement)
            {
                if (reader.Depth == 0 && element != typeof(Document))
                {
                    throw new InvalidDataException("The main part is not a Word document.");
                }

                if (element == typeof(Body) && reader.Depth == 1)
                {
                    inBody = bodySeen = true;
                }
                else if (inBody && SkipElement(reader, element))
                {
                    reader.Skip();
                    readable = !reader.EOF;
                    continue;
                }
                else if (inBody)
                {
                    StartElement(reader, element);
                }
            }
            else if (reader.IsEndElement && inBody)
            {
                if (element == typeof(Body) && reader.Depth == 1) inBody = false;
                else EndElement(reader, element);
            }

            while (_completed.TryDequeue(out var block))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return block;
            }

            readable = reader.Read();
        }

        if (!bodySeen) throw new InvalidDataException("Missing Word document body.");
    }

    private bool SkipElement(OpenXmlReader reader, Type element)
    {
        if (element == typeof(DeletedRun) || element == typeof(MoveFromRun) ||
            element == typeof(AlternateContentFallback) || (!preview && element == typeof(RunProperties)) ||
            element == typeof(RunPropertiesChange) || element == typeof(ParagraphPropertiesChange) || element == typeof(TableCellPropertiesChange))
        {
            return true;
        }

        if (element == typeof(AlternateContentChoice) && _alternatives.TryPeek(out var alternate))
        {
            if (alternate.Chosen) return true;
            alternate.Chosen = true;
        }

        if (element == typeof(SdtContentBlock) || element == typeof(SdtContentRun) ||
            element == typeof(SdtContentRow) || element == typeof(SdtContentCell))
        {
            return _controls.TryPeek(out int depth) && depth == reader.Depth - 1;
        }

        if (element == typeof(SimpleField) && IsTocInstruction(Attribute(reader, "instr")))
        {
            return true;
        }

        return false;
    }

    private void StartElement(OpenXmlReader reader, Type element)
    {
        int depth = reader.Depth;
        if (element == typeof(AlternateContent))
        {
            _alternatives.Push(new ChoiceFrame());
        }
        else if (element == typeof(SdtBlock) || element == typeof(SdtRun) ||
            element == typeof(SdtRow) || element == typeof(SdtCell))
        {
            _controls.Push(-1);
        }
        else if (element == typeof(DocPartGallery) && _controls.Count > 0 &&
            string.Equals(Attribute(reader, "val"), "Table of Contents", StringComparison.OrdinalIgnoreCase))
        {
            _controls.Pop();
            // sdt / sdtPr / docPartObj / docPartGallery
            _controls.Push(depth - 3);
        }
        else if (element == typeof(TableRow))
        {
            _rows.Push(new RowFrame(depth));
        }
        else if (element == typeof(TableCell) && _rows.TryPeek(out var row))
        {
            row.Cell = new CellFrame();
        }
        else if (preview && element == typeof(GridSpan) && _rows.TryPeek(out var spanRow) && spanRow.Cell is { } spanCell)
        {
            spanCell.Span = Math.Clamp(ReadInt(reader) ?? 1, 1, 100);
        }
        else if (element == typeof(VerticalMerge) && _rows.TryPeek(out var containingRow) && containingRow.Cell is { } cell)
        {
            cell.Merged = !string.Equals(Attribute(reader, "val"), "restart", StringComparison.Ordinal);
        }
        else if (element == typeof(Paragraph))
        {
            _paragraphs.Push(new ParagraphFrame(depth));
        }
        else if (_paragraphs.TryPeek(out var paragraph))
        {
            ReadParagraphElement(reader, element, paragraph);
        }
    }

    private void ReadParagraphElement(OpenXmlReader reader, Type element, ParagraphFrame paragraph)
    {
        if (preview)
        {
            string? value = Attribute(reader, "val");
            bool enabled = value is not ("0" or "false" or "off" or "none");
            if (element == typeof(Run)) paragraph.Format = new(0, 0);
            else if (element == typeof(Bold)) paragraph.Format = paragraph.Format with { Bold = enabled };
            else if (element == typeof(Italic)) paragraph.Format = paragraph.Format with { Italic = enabled };
            else if (element == typeof(Underline)) paragraph.Format = paragraph.Format with { Underline = enabled };
            else if (element == typeof(Strike)) paragraph.Format = paragraph.Format with { Strike = enabled };
            else if (element == typeof(Color)) paragraph.Format = paragraph.Format with { Color = value };
            else if (element == typeof(Justification)) paragraph.Alignment = value;
            else if (element == typeof(Indentation) && int.TryParse(Attribute(reader, "left") ?? Attribute(reader, "start"), out int indent))
                paragraph.Indent = Math.Clamp(indent / 15, 0, 180);
            else if (element == typeof(OpenXml::DocumentFormat.OpenXml.Drawing.Blip) && Attribute(reader, "embed") is { } id)
                paragraph.Images.Add(id);
            else if ((element == typeof(Break) && Attribute(reader, "type") == "page") || (element == typeof(PageBreakBefore) && enabled))
                paragraph.PageBreak = true;
        }

        if (reader.Depth == paragraph.Depth + 2 && element == typeof(ParagraphStyleId))
        {
            paragraph.StyleId = Attribute(reader, "val");
        }
        else if (reader.Depth == paragraph.Depth + 2 && element == typeof(OutlineLevel))
        {
            paragraph.Outline = ReadInt(reader);
        }
        else if (reader.Depth == paragraph.Depth + 3 && element == typeof(NumberingId))
        {
            paragraph.NumberId = ReadInt(reader);
        }
        else if (reader.Depth == paragraph.Depth + 3 && element == typeof(NumberingLevelReference))
        {
            paragraph.Level = ReadInt(reader);
        }
        else if (element == typeof(FieldChar))
        {
            ReadFieldMarker(Attribute(reader, "fldCharType"));
        }
        else if (element == typeof(FieldCode) && _fields.TryPeek(out var field) && !field.InResult)
        {
            field.Instruction.Append(reader.GetText());
        }
        else if (_fields.Count == 0 || _fields.All(open => open.InResult && !open.IsToc))
        {
            if (element == typeof(WordText))
            {
                int start = paragraph.Text.Length;
                paragraph.Text.Append(preview ? CanonicalBlocks.Normalize(reader.GetText()) : reader.GetText());
                if (preview) paragraph.Runs.Add(paragraph.Format with { Start = start, End = paragraph.Text.Length });
            }
            else if (element == typeof(TabChar) || element == typeof(Break) || element == typeof(CarriageReturn))
            {
                paragraph.Text.Append(' ');
            }
            else if (element == typeof(NoBreakHyphen))
            {
                paragraph.Text.Append('-');
            }
        }
    }

    private void EndElement(OpenXmlReader reader, Type element)
    {
        if (element == typeof(Paragraph))
        {
            CompleteParagraph(_paragraphs.Pop());
        }
        else if (element == typeof(TableCell) && _rows.TryPeek(out var row) && row.Cell is { } cell)
        {
            if (preview)
            {
                row.Spans.Add(cell.Span);
                row.Runs.AddRange(cell.Runs);
                row.Images.AddRange(cell.Images);
                row.Offset += (cell.Merged ? 0 : cell.Text.Length) + 3;
            }
            row.Cells.Add(cell.Merged ? "" : cell.Text.ToString());
            row.Cell = null;
        }
        else if (element == typeof(TableRow))
        {
            var completed = _rows.Pop();
            var rowContent = new Content(BlockKind.TableRow, completed.Cells.Exists(value => value.Length > 0)
                ? string.Join(" | ", completed.Cells) : "");
            if (preview) rowContent = rowContent with { Style = new([.. completed.Runs], Images: [.. completed.Images], Spans: [.. completed.Spans],
                CellLengths: [.. completed.Cells.Select(cell => cell.Length)]) };
            AttachContent(rowContent, completed.Boxes);
        }
        else if (element == typeof(AlternateContent))
        {
            _alternatives.Pop();
        }
        else if (element == typeof(SdtBlock) || element == typeof(SdtRun) ||
            element == typeof(SdtRow) || element == typeof(SdtCell))
        {
            _controls.Pop();
        }
    }

    private void CompleteParagraph(ParagraphFrame paragraph)
    {
        var (heading, toc, styleId, styleNumberId, styleLevel) = styles.Resolve(paragraph.StyleId, paragraph.Outline);
        var styleNumbering = numbering.ResolveStyle(styleId, styleNumberId, styleLevel);
        int number = paragraph.NumberId ?? styleNumbering?.Id ?? 0;
        int? inheritedLevel = paragraph.NumberId is null ? styleNumbering?.Index ?? styleLevel : styleLevel;
        int level = paragraph.Level ?? inheritedLevel ?? 0;
        bool numbered = number > 0;
        bool hasDirectNumbering = paragraph.NumberId is not null || paragraph.Level is not null;
        string? label = numbered ? numbering.NextLabel(number, level, hasDirectNumbering ? styleNumbering : null) : null;
        if (toc) return;

        string value = CanonicalBlocks.Normalize(paragraph.Text.ToString());
        if (heading is not null) value = value.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            value = "";
        }
        else if (label is not null && CanonicalBlocks.Normalize(label).Trim() is { Length: > 0 } prefix)
        {
            value = $"{prefix} {value.TrimStart()}";
        }

        var kind = heading is not null ? BlockKind.Heading : numbered ? BlockKind.ListItem : BlockKind.Paragraph;
        PreviewStyle? presentation = null;
        if (preview)
        {
            string raw = paragraph.Text.ToString();
            int shift = value.Length - raw.Length;
            if (heading is not null || label is not null)
                shift = value.IndexOf(raw.Trim(), StringComparison.Ordinal) - (raw.Length - raw.TrimStart().Length);
            presentation = new([.. paragraph.Runs.Select(run => run with { Start = run.Start + shift, End = run.End + shift })],
                paragraph.Alignment, paragraph.Indent, [.. paragraph.Images], paragraph.PageBreak,
                Marker: numbered && label is null ? "•" : null);
        }
        AttachContent(new Content(kind, value, heading, presentation), paragraph.Boxes);
    }

    private void AttachContent(Content content, List<Content> boxes)
    {
        _rows.TryPeek(out var row);
        if (_paragraphs.TryPeek(out var anchor) && (row is null || anchor.Depth > row.Depth))
        {
            if (content.Text.Length > 0) anchor.Boxes.Add(content);
            anchor.Boxes.AddRange(boxes);
        }
        else if (row is not null)
        {
            if (row.Cell is { Merged: false } cell)
            {
                if (preview && content.Style is { } style)
                {
                    int shift = row.Offset + cell.Text.Length + (cell.Text.Length > 0 ? 1 : 0);
                    cell.Runs.AddRange(style.Runs.Select(run => run with { Start = run.Start + shift, End = run.End + shift }));
                    cell.Images.AddRange(style.Images ?? []);
                }
                if (content.Text.Length > 0) AppendWord(cell.Text, content.Text);
                row.Boxes.AddRange(boxes);
            }
        }
        else
        {
            if (content.Text.Length > 0 || content.Style is { Images.Length: > 0 } or { PageBreak: true })
                _completed.Enqueue(content);
            foreach (var box in boxes) _completed.Enqueue(box);
        }
    }

    private void ReadFieldMarker(string? marker)
    {
        if (marker == "begin")
        {
            _fields.Push(new FieldFrame());
        }
        else if (marker is "separate" or "end" && _fields.TryPeek(out var field))
        {
            field.IsToc |= IsTocInstruction(field.Instruction.ToString());
            field.InResult = true;
            field.Instruction.Clear();
            if (marker == "end") _fields.Pop();
        }
    }

    private static bool IsTocInstruction(string? value)
    {
        ReadOnlySpan<char> text = value.AsSpan().TrimStart();
        return text.StartsWith("TOC", StringComparison.OrdinalIgnoreCase) &&
            (text.Length == 3 || char.IsWhiteSpace(text[3]) || text[3] == '\\');
    }

    private static int? ReadInt(OpenXmlReader reader) =>
        int.TryParse(Attribute(reader, "val"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? value : null;

    private static string? Attribute(OpenXmlReader reader, string name)
    {
        foreach (var attribute in reader.Attributes)
        {
            if (attribute.LocalName == name) return attribute.Value;
        }

        return null;
    }

    private static void AppendWord(StringBuilder text, string value)
    {
        if (text.Length > 0) text.Append(' ');
        text.Append(value);
    }

    public sealed record Content(BlockKind Kind, string Text, int? Heading = null, PreviewStyle? Style = null);

    private sealed class ParagraphFrame(int depth)
    {
        public int Depth { get; } = depth;
        public StringBuilder Text { get; } = new();
        public List<Content> Boxes { get; } = [];
        public PreviewRun Format { get; set; } = new(0, 0);
        public List<PreviewRun> Runs { get; } = [];
        public List<string> Images { get; } = [];
        public bool PageBreak { get; set; }
        public string? Alignment { get; set; }
        public int Indent { get; set; }
        public string? StyleId { get; set; }
        public int? Outline { get; set; }
        public int? NumberId { get; set; }
        public int? Level { get; set; }
    }

    private sealed class RowFrame(int depth)
    {
        public int Depth { get; } = depth;
        public List<PreviewRun> Runs { get; } = [];
        public List<string> Images { get; } = [];
        public int Offset { get; set; }
        public List<int> Spans { get; } = [];
        public List<string> Cells { get; } = [];
        public List<Content> Boxes { get; } = [];
        public CellFrame? Cell { get; set; }
    }

    private sealed class CellFrame
    {
        public StringBuilder Text { get; } = new();
        public List<PreviewRun> Runs { get; } = [];
        public List<string> Images { get; } = [];
        public int Span { get; set; } = 1;
        public bool Merged { get; set; }
    }

    private sealed class FieldFrame
    {
        public StringBuilder Instruction { get; } = new();
        public bool IsToc { get; set; }
        public bool InResult { get; set; }
    }

    private sealed class ChoiceFrame
    {
        public bool Chosen { get; set; }
    }
}
