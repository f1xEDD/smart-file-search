using System.Collections.Immutable;
using System.Text;
using SmartFileSearch.Core.Extraction;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

namespace SmartFileSearch.DocumentProcessing.Pdf;

internal static class PdfPageLayout
{
    private const char SoftHyphen = '\u00AD';
    private const int MaximumHeadingLength = 100;
    private static readonly UnsupervisedReadingOrderDetector ReadingOrder = new(useRenderingOrder: false);

    public static List<PdfPageBlock> Read(Page page, PdfOutline outline, CancellationToken cancellationToken)
    {
        Word[] words = NearestNeighbourWordExtractor.Instance.GetWords(page.Letters).ToArray();
        double bodySize = MedianSize(page.Letters);
        Dictionary<TextBlock, string[]> tables = PdfTables.Find(words, bodySize);
        var tableWords = tables.Keys.SelectMany(block => block.TextLines).SelectMany(line => line.Words).ToHashSet();
        TextBlock[] layout = [.. DocstrumBoundingBoxes.Instance.GetBlocks(words.Where(word => !tableWords.Contains(word))),
            .. tables.Keys];

        List<PdfPageLine> lines = [];
        // Spatial reading order ignores the PDF's drawing order, which can interleave columns.
        foreach (TextBlock block in ReadingOrder.Get(layout.OrderByDescending(block => block.BoundingBox.Top)
                     .ThenBy(block => block.BoundingBox.Left).ToArray()))
        {
            cancellationToken.ThrowIfCancellationRequested();
            tables.TryGetValue(block, out string[]? cells);
            bool startsBlock = true;
            for (int index = 0; index < block.TextLines.Count; index++)
            {
                TextLine line = block.TextLines[index];
                string text = cells is null ? Normalize(line.Text) : cells[index];
                if (text.Length == 0)
                {
                    continue;
                }

                lines.Add(new PdfPageLine(text, GetRegion(page.Number, line.BoundingBox),
                    MedianSize(line.Words.SelectMany(word => word.Letters)), startsBlock,
                    cells is not null, line.Text.TrimEnd().EndsWith(SoftHyphen)));
                startsBlock = false;
            }
        }

        Dictionary<int, PdfOutlineAnchor> anchors = outline.FindAnchors(page.Number, lines);
        // Rank short lines by distinct half-point font sizes among the page's heading candidates.
        var headingSizes = outline.HasBookmarks ? [] : lines.Where(line => IsHeading(line, bodySize))
            .Select(line => SizeRankKey(line.FontSize)).Distinct().OrderDescending().ToArray();

        List<PdfPageBlock> blocks = [];
        var paragraph = new StringBuilder();
        var regions = ImmutableArray.CreateBuilder<PdfRegion>();
        PdfPageLine? previous = null;

        for (int index = 0; index < lines.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PdfPageLine line = lines[index];
            anchors.TryGetValue(index, out PdfOutlineAnchor? anchor);
            int level = anchor is { MatchesTitle: true } ? anchor.Path.Length : 0;
            if (headingSizes.Length > 0 && IsHeading(line, bodySize))
            {
                level = Array.IndexOf(headingSizes, SizeRankKey(line.FontSize)) + 1;
            }

            if (line.StartsBlock || line.IsTableRow || level > 0 || anchor is not null)
            {
                FlushParagraph();
            }

            if (anchor is not null)
            {
                outline.SetPath(anchor.MatchesTitle ? anchor.Path.RemoveAt(anchor.Path.Length - 1) : anchor.Path);
            }

            if (level > 0)
            {
                outline.TrimPath(level - 1);
                blocks.Add(new PdfPageBlock(BlockKind.Heading, line.Text, [line.Region], outline.CurrentPath, level));
                outline.SetPath(anchor?.Path ?? outline.CurrentPath.Headings.Add(line.Text));
            }
            else if (line.IsTableRow)
            {
                blocks.Add(new PdfPageBlock(BlockKind.TableRow, line.Text, [line.Region], outline.CurrentPath));
            }
            else
            {
                AppendLine(paragraph, previous, line.Text);
                regions.Add(line.Region);
                previous = line;
            }
        }

        FlushParagraph();
        return blocks;

        void FlushParagraph()
        {
            if (paragraph.Length > 0)
            {
                blocks.Add(new PdfPageBlock(BlockKind.Paragraph, paragraph.ToString(), regions.ToImmutable(), outline.CurrentPath));
                paragraph.Clear();
                regions.Clear();
                previous = null;
            }
        }
    }

    internal static string Normalize(string text) =>
        string.Join(' ', text.Replace("\u00AD", "", StringComparison.Ordinal)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool IsHeading(PdfPageLine line, double bodySize) =>
        !line.IsTableRow && bodySize > 0 && line.FontSize >= 1.2 * bodySize && line.Text.Length <= MaximumHeadingLength;

    private static double SizeRankKey(double size) => Math.Round(size * 2);

    private static double MedianSize(IEnumerable<Letter> letters)
    {
        double[] sizes = letters.Where(letter => letter.PointSize > 0 && double.IsFinite(letter.PointSize) &&
                !string.IsNullOrWhiteSpace(letter.Value))
            .Select(letter => letter.PointSize).Order().ToArray();
        if (sizes.Length == 0)
        {
            return 0;
        }

        return (sizes[(sizes.Length - 1) / 2] + sizes[sizes.Length / 2]) / 2;
    }

    private static PdfRegion GetRegion(int pageNumber, PdfRectangle bounds)
    {
        PdfPoint[] corners = [bounds.TopLeft, bounds.TopRight, bounds.BottomLeft, bounds.BottomRight];
        return new PdfRegion(pageNumber, corners.Min(point => point.X), corners.Min(point => point.Y),
            corners.Max(point => point.X), corners.Max(point => point.Y));
    }

    private static void AppendLine(StringBuilder paragraph, PdfPageLine? previous, string text)
    {
        if (previous is not null)
        {
            bool lowercase = Rune.TryGetRuneAt(text, 0, out Rune first) && Rune.IsLower(first);
            if (lowercase && previous.EndsWithSoftHyphen)
            {
                // Normalization already removed the soft hyphen.
                paragraph.Append(text);
                return;
            }

            if (lowercase && previous.Text[^1] is '-' or '\u2010')
            {
                paragraph.Length--;
            }
            else
            {
                paragraph.Append(' ');
            }
        }

        paragraph.Append(text);
    }
}

internal sealed record PdfPageLine(
    string Text, PdfRegion Region, double FontSize, bool StartsBlock, bool IsTableRow, bool EndsWithSoftHyphen);

internal sealed record PdfPageBlock(
    BlockKind Kind, string Text, ImmutableArray<PdfRegion> Regions, SectionPath SectionPath, int? HeadingLevel = null);
