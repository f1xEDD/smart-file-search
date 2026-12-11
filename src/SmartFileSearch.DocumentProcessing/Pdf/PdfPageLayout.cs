using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using SmartFileSearch.Core.Extraction;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

namespace SmartFileSearch.DocumentProcessing.Pdf;

internal static partial class PdfPageLayout
{
    private const char SoftHyphen = '\u00AD';
    private static readonly UnsupervisedReadingOrderDetector ReadingOrder = new(useRenderingOrder: false);

    public static List<PdfPageLine> ReadLines(Page page, IReadOnlyList<Letter> letters, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Word[] words = NearestNeighbourWordExtractor.Instance.GetWords(letters).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<TextBlock> textBlocks = DocstrumBoundingBoxes.Instance.GetBlocks(words);
        Dictionary<TextBlock, string[]> tables = PdfTables.Find(words, textBlocks, MedianSize(letters));
        var tableWords = tables.Keys.SelectMany(block => block.TextLines).SelectMany(line => line.Words).ToHashSet();
        IEnumerable<TextBlock> layout = tables.Count == 0 ? textBlocks :
            DocstrumBoundingBoxes.Instance.GetBlocks(words.Where(word => !tableWords.Contains(word))).Concat(tables.Keys);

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
                    cells is not null, line.Text.TrimEnd().EndsWith(SoftHyphen), TocLeader().IsMatch(line.Text)));
                startsBlock = false;
            }
        }

        return lines;
    }

    public static List<PdfPageBlock> ReadBlocks(int pageNumber, IReadOnlyList<PdfPageLine> lines,
        PdfOutline outline, PdfHeadings headings, CancellationToken cancellationToken)
    {
        if (IsTocRegion(lines.Count(line => line.IsTocLine), lines.Count))
        {
            return [];
        }

        lines = RemoveTocRegionsAndLines(lines);
        Dictionary<int, PdfOutlineAnchor> anchors = outline.FindAnchors(pageNumber, lines);
        double bodySize = outline.HasBookmarks ? 0 : headings.UpdateBodySize(lines);

        List<PdfPageBlock> blocks = [];
        var paragraph = new StringBuilder();
        var regions = ImmutableArray.CreateBuilder<PdfRegion>();
        PdfPageLine? previous = null;

        for (int index = 0; index < lines.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PdfPageLine line = lines[index];
            anchors.TryGetValue(index, out PdfOutlineAnchor? anchor);
            bool isHeading = IsHeading(line, bodySize);

            if (line.StartsBlock || line.IsTableRow || isHeading || anchor is not null)
            {
                FlushParagraph();
            }

            if (anchor is not null)
            {
                outline.SetPath(anchor.LineCount > 0 ? anchor.Path.RemoveAt(anchor.Path.Length - 1) : anchor.Path);
            }

            if (isHeading || anchor is { LineCount: > 0 })
            {
                int next = index + 1;
                if (anchor is { LineCount: > 0 })
                {
                    next = index + anchor.LineCount;
                }
                else
                {
                    while (next < lines.Count && !lines[next].StartsBlock && IsHeading(lines[next], bodySize) &&
                           lines[next].FontSize == line.FontSize)
                    {
                        next++;
                    }
                }

                var title = new StringBuilder(line.Text);
                regions.Add(line.Region);
                for (int continuation = index + 1; continuation < next; continuation++)
                {
                    AppendLine(title, lines[continuation - 1], lines[continuation].Text);
                    regions.Add(lines[continuation].Region);
                }

                string heading = title.ToString();
                if (isHeading)
                {
                    outline.SetPath(headings.Open(line.FontSize, heading));
                }

                int level = outline.CurrentPath.Headings.Length + 1;
                blocks.Add(new PdfPageBlock(BlockKind.Heading, heading, regions.ToImmutable(), outline.CurrentPath, level));
                outline.SetPath(anchor?.Path ?? outline.CurrentPath.Headings.Add(heading));
                regions.Clear();
                index = next - 1;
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
                blocks.Add(new PdfPageBlock(BlockKind.Paragraph, paragraph.ToString(), regions.ToImmutable(),
                    outline.CurrentPath, EndsWithSoftHyphen: previous!.EndsWithSoftHyphen));
                paragraph.Clear();
                regions.Clear();
                previous = null;
            }
        }
    }

    // ADR 0001 §24: drop TOC lines, and drop an entire page or layout block when TOC density is at least 60%.
    [GeneratedRegex(@"(?<![.…·])[.…·]{5,}\s*\d+\s*$")]
    private static partial Regex TocLeader();

    private static bool IsTocRegion(int tocLines, int lineCount) => tocLines > 0 && 5L * tocLines >= 3L * lineCount;

    private static IReadOnlyList<PdfPageLine> RemoveTocRegionsAndLines(IReadOnlyList<PdfPageLine> lines)
    {
        if (!lines.Any(line => line.IsTocLine))
        {
            return lines;
        }

        List<PdfPageLine> retained = [];
        for (int start = 0; start < lines.Count;)
        {
            int end = start + 1;
            int tocLines = lines[start].IsTocLine ? 1 : 0;
            while (end < lines.Count && !lines[end].StartsBlock)
            {
                tocLines += lines[end].IsTocLine ? 1 : 0;
                end++;
            }

            if (!IsTocRegion(tocLines, end - start))
            {
                bool startsBlock = true;
                for (int index = start; index < end; index++)
                {
                    PdfPageLine line = lines[index];
                    if (line.IsTocLine)
                    {
                        startsBlock = true;
                        continue;
                    }

                    retained.Add(line with { StartsBlock = startsBlock });
                    startsBlock = false;
                }
            }

            start = end;
        }

        return retained;
    }

    internal static string Normalize(string text) =>
        string.Join(' ', text.Replace("\u00AD", "", StringComparison.Ordinal)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool IsHeading(PdfPageLine line, double bodySize) =>
        !line.IsTableRow && bodySize > 0 && line.FontSize >= PdfHeadings.MinimumSizeRatio * bodySize &&
        line.Text.Length <= PdfHeadings.MaximumTitleLength;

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

    public static bool HasFiniteCoordinates(Letter letter) =>
        IsFinite(letter.StartBaseLine) && IsFinite(letter.EndBaseLine) && double.IsFinite(letter.Width) &&
        IsFinite(letter.BoundingBox) && IsFinite(letter.GlyphRectangleLoose);

    private static bool IsFinite(PdfPoint point) => double.IsFinite(point.X) && double.IsFinite(point.Y);

    private static bool IsFinite(PdfRectangle bounds) =>
        IsFinite(bounds.TopLeft) && IsFinite(bounds.TopRight) && IsFinite(bounds.BottomLeft) && IsFinite(bounds.BottomRight);

    public static bool EndsWithHyphen(string text) => text[^1] is '-' or '\u2010';

    public static bool TryJoinHyphen(string left, bool softHyphen, string right, out bool removeHyphen)
    {
        removeHyphen = false;
        if (!Rune.TryGetRuneAt(right, 0, out Rune first))
        {
            return false;
        }

        if (softHyphen)
        {
            return Rune.IsLetterOrDigit(first);
        }

        if (!EndsWithHyphen(left) || !Rune.IsLetterOrDigit(first))
        {
            return false;
        }

        ReadOnlySpan<char> prefix = left.AsSpan((left.LastIndexOf(' ') + 1)..^1);
        bool hasUpperOrDigit = false;
        bool hasLower = false;
        foreach (Rune rune in prefix.EnumerateRunes())
        {
            hasUpperOrDigit |= Rune.IsUpper(rune) || Rune.IsDigit(rune);
            hasLower |= Rune.IsLower(rune);
        }

        ReadOnlySpan<char> suffix = right.AsSpan();
        int length = 0;
        while (length < suffix.Length && char.IsLetter(suffix[length]))
        {
            length++;
        }

        bool keepHyphen = (hasUpperOrDigit && !hasLower) || Rune.IsUpper(first) || Rune.IsDigit(first) ||
            prefix.Equals("кое", StringComparison.OrdinalIgnoreCase) ||
            prefix.Equals("из", StringComparison.OrdinalIgnoreCase) ||
            prefix.Equals("по", StringComparison.OrdinalIgnoreCase) ||
            suffix[..length] is "то" or "либо" or "нибудь" or "ка" or "таки";
        removeHyphen = !keepHyphen && Rune.IsLower(first);
        return keepHyphen || removeHyphen;
    }

    private static void AppendLine(StringBuilder paragraph, PdfPageLine? previous, string text)
    {
        if (previous is not null)
        {
            if (TryJoinHyphen(previous.Text, previous.EndsWithSoftHyphen, text, out bool removeHyphen))
            {
                if (removeHyphen)
                {
                    paragraph.Length--;
                }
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
    string Text, PdfRegion Region, double FontSize, bool StartsBlock, bool IsTableRow, bool EndsWithSoftHyphen,
    bool IsTocLine = false);

internal sealed record PdfPageBlock(
    BlockKind Kind, string Text, ImmutableArray<PdfRegion> Regions, SectionPath SectionPath,
    int? HeadingLevel = null, bool EndsWithSoftHyphen = false);
