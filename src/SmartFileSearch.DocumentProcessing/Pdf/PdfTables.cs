using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis;

namespace SmartFileSearch.DocumentProcessing.Pdf;

internal static class PdfTables
{
    public static Dictionary<TextBlock, string[]> Find(IReadOnlyList<Word> words,
        IReadOnlyList<TextBlock> layout, double bodySize)
    {
        Dictionary<TextBlock, string[]> tables = [];
        if (bodySize <= 0)
        {
            return tables;
        }

        // Group horizontal words sharing a baseline, then look for runs of at least three
        // equally spaced rows with aligned cell starts. Limit cell size and gaps to
        // favor short table values over separate columns of prose.
        List<List<Word>> baselines = [];
        foreach (Word word in words.Where(word => word.TextOrientation == TextOrientation.Horizontal)
                     .OrderByDescending(GetBaseline))
        {
            if (baselines.Count == 0 || GetBaseline(baselines[^1][0]) - GetBaseline(word) > 2)
            {
                baselines.Add([]);
            }

            baselines[^1].Add(word);
        }

        TableRow?[] rows = baselines.Select(line => CreateRow(line, bodySize)).ToArray();
        var proseStarts = layout.Where(block => block.TextLines.Count >= 3)
            .SelectMany(block => block.TextLines.Where(line => line.Words.Count >= 4 &&
                line.BoundingBox.Width >= 0.8 * block.BoundingBox.Width))
            .ToDictionary(line => line.Words[0], line => line.Words);
        for (int start = 0; start < rows.Length;)
        {
            if (rows[start] is not { } first)
            {
                start++;
                continue;
            }

            int end = start + 1;
            double spacing = 0;
            TableRow previous = first;
            while (end < rows.Length && rows[end] is { } next && Align(first, next))
            {
                double gap = previous.Baseline - next.Baseline;
                if (gap > 3 * bodySize || (end > start + 1 && Math.Abs(gap - spacing) > Math.Max(3, spacing / 4)))
                {
                    break;
                }

                if (end == start + 1)
                {
                    spacing = gap;
                }

                previous = next;
                end++;
            }

            if (end - start >= 3)
            {
                TableRow[] run = rows[start..end].Select(row => row!).ToArray();
                if (IsTable(run, proseStarts))
                {
                    tables.Add(new TextBlock(run.Select(row => new TextLine(row.Words)).ToArray()),
                        run.Select(row => row.Text).ToArray());
                }

                start = end;
            }
            else
            {
                start++;
            }
        }

        return tables;
    }

    private static TableRow? CreateRow(List<Word> baseline, double bodySize)
    {
        Word[] words = baseline.OrderBy(word => word.BoundingBox.Left).ToArray();
        List<List<Word>> cells = [[words[0]]];
        double right = words[0].BoundingBox.Right;
        foreach (Word word in words.Skip(1))
        {
            double gap = word.BoundingBox.Left - right;
            if (gap >= 2 * bodySize)
            {
                cells.Add([]);
            }

            cells[^1].Add(word);
            right = Math.Max(right, word.BoundingBox.Right);
        }

        if (cells.Count < 2)
        {
            return null;
        }

        string[] texts = cells.Select(cell => PdfPageLayout.Normalize(string.Join(' ', cell.Select(word => word.Text)))).ToArray();
        return texts.Any(string.IsNullOrEmpty) ? null : new TableRow(words, cells,
            GetBaseline(baseline[0]), string.Join(" | ", texts));
    }

    private static bool IsTable(TableRow[] rows, Dictionary<Word, IReadOnlyList<Word>> proseStarts)
    {
        int columns = rows[0].Cells.Count;
        if (columns == 2 && Enumerable.Range(0, columns).All(column => rows.Any(row => row.Cells[column].Count > 3)))
        {
            return false;
        }

        if (rows.All(row => row.Cells.All(cell =>
                proseStarts.TryGetValue(cell[0], out IReadOnlyList<Word>? line) && cell.SequenceEqual(line))))
        {
            return false;
        }

        return rows.All(row => row.Cells.Zip(row.Cells.Skip(1)).All(pair =>
        {
            double previousRight = pair.First.Max(word => word.BoundingBox.Right);
            double nextLeft = pair.Second[0].BoundingBox.Left;
            double previousWidth = previousRight - pair.First[0].BoundingBox.Left;
            double nextWidth = pair.Second.Max(word => word.BoundingBox.Right) - nextLeft;
            return nextLeft - previousRight >= Math.Min(previousWidth, nextWidth);
        }));
    }

    private static bool Align(TableRow first, TableRow next) =>
        first.Cells.Count == next.Cells.Count &&
        first.Cells.Zip(next.Cells).All(pair => Math.Abs(pair.First[0].BoundingBox.Left - pair.Second[0].BoundingBox.Left) <= 4);

    private static double GetBaseline(Word word) => word.Letters[0].StartBaseLine.Y;

    private sealed record TableRow(Word[] Words, List<List<Word>> Cells, double Baseline, string Text);
}
