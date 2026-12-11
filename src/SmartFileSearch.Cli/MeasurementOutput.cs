using System.Globalization;
using System.Text;
using SmartFileSearch.Application.Evaluation;

namespace SmartFileSearch.Cli;

/// <summary>Evaluation JSON v1. Reports macro averages for answerable queries, no-answer rates,
/// and per-query diagnostics. Baseline and deltas are null unless a baseline was supplied.
/// Deltas are measured minus baseline. Ranks are one-based, or null if absent in the first 20.</summary>
internal sealed record EvalOutput(int SchemaVersion, EvaluationReport Report, EvaluationBaseline? Baseline,
    EvaluationBaseline? Deltas)
{
    public RankChange[] WorsenedRanks => Baseline is null ? [] : Report.WorsenedRanks(Baseline);

    public string Format()
    {
        var output = new StringBuilder();
        WriteSummary("Measured", Report.Overall, Report.Classes);
        if (Baseline is not null && Deltas is not null)
        {
            WriteSummary("Baseline", Baseline.Overall, Baseline.Classes);
            WriteSummary("Delta", Deltas.Overall, Deltas.Classes);
            output.AppendLine().AppendLine("Worsened first-relevant ranks");
            foreach (var change in WorsenedRanks)
            {
                string current = change.CurrentRank?.ToString(CultureInfo.InvariantCulture) ?? "absent in top 20";
                output.AppendLine(CultureInfo.InvariantCulture, $"{change.Id}\t{change.PreviousRank} -> {current}");
            }
        }

        output.AppendLine().AppendLine("Queries behind rank 1 or unexpected results");
        foreach (var query in Report.Queries.Where(query => query.ExpectedNoAnswer
                     ? !query.NoRelevantResults : query.Measurement.DirectAnswerRank != 1))
        {
            string rank = query.ExpectedNoAnswer ? "unexpected results" :
                query.Measurement.DirectAnswerRank?.ToString(CultureInfo.InvariantCulture) ?? "absent in top 20";
            output.AppendLine(CultureInfo.InvariantCulture, $"{query.Id}\t{query.Class}\t{rank}");
        }
        return output.ToString().TrimEnd();

        void WriteSummary(string label, MeasurementSummary overall, IEnumerable<KeyValuePair<string, MeasurementSummary>> classes)
        {
            output.AppendLine(label);
            output.AppendLine("Class                          Rated  Empty     P@5  P@5norm    R@10  MRR@10  nDCG@10  No-answer  P@5 ceiling  Success@5  Grade-0 above");
            WriteRow("Overall", overall);
            foreach (var (name, summary) in classes)
            {
                WriteRow(name, summary);
            }
        }

        void WriteRow(string label, MeasurementSummary summary)
        {
            var metrics = summary.Metrics;
            string normalized = metrics.PrecisionAt5Normalized?.ToString("F3", CultureInfo.InvariantCulture) ?? "—";
            string noAnswer = summary.NoAnswerRate?.ToString("F3", CultureInfo.InvariantCulture) ?? "—";
            string ceiling = summary.PrecisionAt5Ceiling?.ToString("F3", CultureInfo.InvariantCulture) ?? "—";
            string success = summary.SuccessAt5?.ToString("F3", CultureInfo.InvariantCulture) ?? "—";
            output.AppendLine(CultureInfo.InvariantCulture,
                $"{label,-30} {summary.AnswerableQueries,5}  {summary.NoAnswerQueries,5}  {metrics.PrecisionAt5,6:F3}  {normalized,7}  {metrics.RecallAt10,6:F3}  {metrics.MrrAt10,6:F3}  {metrics.NdcgAt10,7:F3}  {noAnswer,9}  {ceiling,11}  {success,9}  {summary.DistractorsAboveRelevant,13}");
        }
    }
}

/// <summary>Benchmark JSON v1. Times are milliseconds, sizes are bytes and index-to-text is a ratio.
/// Peak working set is sampled during indexing, after workload generation. Search samples include answered queries. Marker pages are populated for the generated workload.</summary>
internal sealed record BenchmarkOutput(int SchemaVersion, BenchmarkReport Report)
{
    public static string Format(BenchmarkReport value) => FormattableString.Invariant($"""
        Measurement                   Value
        PDF pages                     {value.PageCount,9}
        Index fragments               {value.FragmentCount,9}
        Extraction (ms)               {value.ExtractionMs,9:F2}
        Indexing excl. extraction (ms){value.IndexingMs,9:F2}
        Total build (ms)              {value.TotalBuildMs,9:F2}
        Smart queries with results    {value.AnsweredQueries,5}/{value.QueryCount}
        Search p50 (ms)               {value.SearchP50Ms,9:F2}
        Search p95 (ms)               {value.SearchP95Ms,9:F2}
        Search max (ms)               {value.SearchMaxMs,9:F2}
        Peak working set (MiB)        {value.PeakWorkingSetBytes / 1048576d,9:F2}
        Extracted text (bytes)        {value.ExtractedTextBytes,9}
        Index (bytes)                 {value.IndexBytes,9}
        Index / extracted text        {value.IndexToTextRatio,9:F3}
        Generated marker pages        {value.MarkerPageStart}–{value.MarkerPageEnd}
        """);
}
