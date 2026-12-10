using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis;

namespace SmartFileSearch.DocumentProcessing.Pdf;

internal static class PdfTables
{
    public static Dictionary<TextBlock, string[]> Find(IReadOnlyList<Word> words, double bodySize)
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
                tables.Add(new TextBlock(run.Select(row => new TextLine(row.Words)).ToArray()),
                    run.Select(row => row.Text).ToArray());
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
            if (gap > 10 * bodySize)
            {
                return null;
            }

            if (gap >= 2 * bodySize)
            {
                cells.Add([]);
            }

            cells[^1].Add(word);
            right = Math.Max(right, word.BoundingBox.Right);
        }

        if (cells.Count < 2 || cells.Any(cell => cell.Count > 6))
        {
            return null;
        }

        string[] texts = cells.Select(cell => PdfPageLayout.Normalize(string.Join(' ', cell.Select(word => word.Text)))).ToArray();
        return texts.Any(string.IsNullOrEmpty) ? null : new TableRow(words,
            cells.Select(cell => cell[0].BoundingBox.Left).ToArray(), GetBaseline(baseline[0]), string.Join(" | ", texts));
    }

    private static bool Align(TableRow first, TableRow next) =>
        first.Starts.Length == next.Starts.Length &&
        first.Starts.Zip(next.Starts).All(pair => Math.Abs(pair.First - pair.Second) <= 4);

    private static double GetBaseline(Word word) => word.Letters[0].StartBaseLine.Y;

    private sealed record TableRow(Word[] Words, double[] Starts, double Baseline, string Text);
}
