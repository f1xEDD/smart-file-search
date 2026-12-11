namespace SmartFileSearch.Search.Evaluation;

/// <summary>A unique substring scored from 0 (irrelevant) to 3 (direct answer).</summary>
public sealed record Judgment(string Doc, string Anchor, int Grade);

public sealed record RankedExcerpt(string Doc, string Text);

public sealed record QualityMetrics(double PrecisionAt5, double RecallAt10, double MrrAt10, double NdcgAt10,
    double? PrecisionAt5Normalized = null)
{
    public static QualityMetrics Mean(IEnumerable<QualityMetrics> scores)
    {
        var items = scores.ToArray();
        return items.Length == 0 ? new(0, 0, 0, 0) : new(
            items.Average(score => score.PrecisionAt5), items.Average(score => score.RecallAt10),
            items.Average(score => score.MrrAt10), items.Average(score => score.NdcgAt10),
            items.Average(score => score.PrecisionAt5Normalized));
    }

    public QualityMetrics Subtract(QualityMetrics baseline) => new(
        PrecisionAt5 - baseline.PrecisionAt5, RecallAt10 - baseline.RecallAt10,
        MrrAt10 - baseline.MrrAt10, NdcgAt10 - baseline.NdcgAt10,
        PrecisionAt5Normalized - baseline.PrecisionAt5Normalized);
}

public sealed record QueryMeasurement(QualityMetrics Metrics, int? FirstRelevantRank, int? DirectAnswerRank,
    double PrecisionAt5Ceiling, bool SuccessAt5, bool DistractorAboveRelevant);

/// <summary>Computes cutoff metrics from ranked excerpts and anchor judgments.</summary>
public static class AnchorScoring
{
    public static QueryMeasurement Score(IReadOnlyList<RankedExcerpt> hits, IEnumerable<Judgment> judgments)
    {
        var normalized = judgments.Select(item => item with { Anchor = NormalizeAnchor(item.Anchor) }).ToArray();
        var distractors = normalized.Where(item => item.Grade == 0).ToArray();
        var relevant = normalized.Where(item => item.Grade > 0)
            .OrderByDescending(item => item.Grade).ThenBy(item => item.Doc, StringComparer.Ordinal)
            .ThenBy(item => item.Anchor, StringComparer.Ordinal).ToArray();
        var credited = new HashSet<Judgment>();
        double ideal = relevant.Take(10).Select((item, index) => Gain(item.Grade, index + 1)).Sum();
        double dcg = 0;
        int topFive = 0;
        int topFiveAnchors = 0;
        int recalled = 0;
        int? first = null;
        int? direct = null;
        int? distractor = null;
        for (int index = 0; index < hits.Count; index++)
        {
            int rank = index + 1;
            RankedExcerpt hit = hits[index];
            string text = NormalizeAnchor(hit.Text);
            bool Matches(Judgment item) => item.Doc == hit.Doc && text.Contains(item.Anchor, StringComparison.Ordinal);
            var matching = relevant.Where(Matches).ToArray();
            if (matching.Length == 0 && distractors.Any(Matches))
            {
                distractor ??= rank;
            }
            if (matching.Any(item => item.Grade == 3))
            {
                direct ??= rank;
            }

            // Precision and DCG count one hit per rank. Recall counts every newly covered anchor.
            var newlyCovered = matching.Where(credited.Add).ToArray();
            if (newlyCovered.Length == 0)
            {
                continue;
            }

            first ??= rank;
            if (rank <= 5)
            {
                topFive++;
                topFiveAnchors += newlyCovered.Length;
            }
            if (rank <= 10)
            {
                recalled += newlyCovered.Length;
                dcg += Gain(newlyCovered[0].Grade, rank);
            }
        }

        int precisionDenominator = Math.Min(relevant.Length, 5);
        return new QueryMeasurement(new QualityMetrics(topFive / 5d,
            relevant.Length == 0 ? 0 : recalled / (double)relevant.Length,
            first is <= 10 ? 1d / first.Value : 0, ideal == 0 ? 0 : dcg / ideal,
            precisionDenominator == 0 ? null : topFiveAnchors / (double)precisionDenominator), first, direct,
            precisionDenominator / 5d, first is <= 5,
            distractor is <= 20 && (first is null || distractor < first));
    }

    public static string NormalizeAnchor(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static double Gain(int grade, int rank) => (Math.Pow(2, grade) - 1) / Math.Log2(rank + 1);
}
