using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace SmartFileSearch.Application.Evaluation;

internal static class EvaluationDocx
{
    private enum Kind { Heading, Paragraph, Row, ListItem, Toc }
    private sealed record Entry(Kind Kind, string? Text, int? Level, string[]? Cells);

    public static async Task GenerateAsync(string source, string destination, CancellationToken cancellationToken)
    {
        var entries = await EvaluationFiles.ReadAsync<Entry[]>(source, cancellationToken).ConfigureAwait(false);
        using var package = WordprocessingDocument.Create(destination, WordprocessingDocumentType.Document);
        var main = package.AddMainDocumentPart();
        var styles = main.AddNewPart<StyleDefinitionsPart>("rId1");
        styles.Styles = new Styles(HeadingStyle(1, "heading 1"), HeadingStyle(2, "heading 2"));
        var numbering = main.AddNewPart<NumberingDefinitionsPart>("rId2");
        numbering.Numbering = new Numbering(
            new AbstractNum(DecimalLevel(0, "%1"), DecimalLevel(1, "%1.%2")) { AbstractNumberId = 1 },
            new AbstractNum(DecimalLevel(0, "%1.")) { AbstractNumberId = 2 },
            new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 },
            new NumberingInstance(new AbstractNumId { Val = 2 }) { NumberID = 2 });

        using var writer = OpenXmlWriter.Create(main);
        writer.WriteStartElement(new Document());
        writer.WriteStartElement(new Body());
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is { Kind: Kind.Toc, Text: { } marker })
            {
                writer.WriteElement(new Paragraph(Field(FieldCharValues.Begin),
                    new Run(new FieldCode(" TOC \\o \"1-2\" ") { Space = SpaceProcessingModeValues.Preserve }),
                    Field(FieldCharValues.Separate), new Run(new Text(marker))));
                foreach (var heading in entries.Where(item => item.Kind == Kind.Heading))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteElement(Paragraph(heading.Text ?? throw InvalidEntry(source)));
                }

                writer.WriteElement(new Paragraph(Field(FieldCharValues.End)));
                continue;
            }

            OpenXmlElement element = entry.Kind switch
            {
                Kind.Row when entry.Cells is { Length: > 0 } cells =>
                    new Table(new TableRow(cells.Select(cell => new TableCell(Paragraph(cell))))),
                Kind.Heading when entry is { Text: { } text, Level: 1 or 2 } =>
                    WithNumber(text, 1, entry.Level.Value - 1, StyleId(entry.Level.Value)),
                Kind.ListItem when entry.Text is { } text => WithNumber(text, 2, 0, null),
                Kind.Paragraph when entry.Text is { } text => Paragraph(text),
                _ => throw InvalidEntry(source)
            };
            writer.WriteElement(element);
        }

        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static string StyleId(int level) => FormattableString.Invariant($"Heading{level}");

    private static Style HeadingStyle(int level, string name) =>
        new(new StyleName { Val = name }) { StyleId = StyleId(level), Type = StyleValues.Paragraph };

    private static Level DecimalLevel(int index, string template) => new(new StartNumberingValue { Val = 1 },
        new NumberingFormat { Val = NumberFormatValues.Decimal }, new LevelText { Val = template }) { LevelIndex = index };

    private static Paragraph Paragraph(string text) => new(new Run(new Text(text)));

    private static Run Field(FieldCharValues type) => new(new FieldChar { FieldCharType = type });

    private static EvaluationDataException InvalidEntry(string source) => new($"Invalid DOCX corpus entry in '{source}'.");

    private static Paragraph WithNumber(string text, int id, int level, string? style)
    {
        var properties = new ParagraphProperties();
        if (style is not null) properties.AppendChild(new ParagraphStyleId { Val = style });
        properties.AppendChild(new NumberingProperties(new NumberingLevelReference { Val = level }, new NumberingId { Val = id }));
        return new Paragraph(properties, new Run(new Text(text)));
    }
}
