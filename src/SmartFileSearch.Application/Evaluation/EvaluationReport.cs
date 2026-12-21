using SmartFileSearch.Search.Evaluation;

namespace SmartFileSearch.Application.Evaluation;

public sealed record MeasurementSummary(int AnswerableQueries, int NoAnswerQueries, QualityMetrics Metrics,
    double? NoAnswerRate, double? PrecisionAt5Ceiling, double? SuccessAt5, int DistractorsAboveRelevant);

public sealed record QueryReport(string Id, string Class, string Doc, bool ExpectedNoAnswer, bool NoRelevantResults,
    QueryMeasurement Measurement, double[] RankedScores, string[] UnexpectedDocuments);

public sealed record DocumentMeasurement(string Id, int? PageCount, int FragmentCount, string? PdfSha256,
    int SectionsWithMultipleFragments, string[] SameSectionContrastQueries, string Format);
public sealed record RankChange(string Id, int PreviousRank, int? CurrentRank);

public sealed record HeldOutMeasurement(int Questions, int Documents, int High, int Medium, int Low, int Lexical)
{
    public int HighPairs { get; init; }
    public int MediumPairs { get; init; }
}

public sealed record EvaluationReport(MeasurementSummary Overall, SortedDictionary<string, MeasurementSummary> Classes,
    QueryReport[] Queries, DocumentMeasurement[] Documents, SortedDictionary<string, MeasurementSummary> Formats)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public EmbeddingMeasurement? Embedding { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HeldOutMeasurement? HeldOut { get; init; }

    public EvaluationBaseline ToBaseline() => new(Overall, Classes, new SortedDictionary<string, int?>(
        Queries.Where(query => !query.ExpectedNoAnswer).ToDictionary(query => query.Id,
            query => query.Measurement.FirstRelevantRank, StringComparer.Ordinal), StringComparer.Ordinal));

    public RankChange[] WorsenedRanks(EvaluationBaseline baseline) =>
        [.. Queries.Where(query => !query.ExpectedNoAnswer && baseline.FirstRelevantRanks is not null)
            .Select(query => (query.Id, Current: query.Measurement.FirstRelevantRank,
                Previous: baseline.FirstRelevantRanks!.GetValueOrDefault(query.Id)))
            .Where(query => query.Previous is int rank && (query.Current is null || query.Current > rank))
            .Select(query => new RankChange(query.Id, query.Previous!.Value, query.Current))];
}

public sealed record EmbeddingMeasurement(string Backend, double BuildMs, double QueryP95Ms,
    long PeakWorkingSetBytes, long TotalVectorBytes, long LargestInMemoryVectorBytes);

public sealed record EvaluationBaseline(MeasurementSummary Overall, SortedDictionary<string, MeasurementSummary> Classes,
    SortedDictionary<string, int?>? FirstRelevantRanks)
{
    public EvaluationBaseline CompareTo(EvaluationBaseline baseline) => new(
        Difference(Overall, baseline.Overall),
        new SortedDictionary<string, MeasurementSummary>(
            Classes.Where(item => baseline.Classes.ContainsKey(item.Key)).ToDictionary(
                item => item.Key, item => Difference(item.Value, baseline.Classes[item.Key]), StringComparer.Ordinal),
            StringComparer.Ordinal), null);

    private static MeasurementSummary Difference(MeasurementSummary current, MeasurementSummary baseline) => new(
        current.AnswerableQueries - baseline.AnswerableQueries, current.NoAnswerQueries - baseline.NoAnswerQueries,
        current.Metrics.Subtract(baseline.Metrics), current.NoAnswerRate - baseline.NoAnswerRate,
        current.PrecisionAt5Ceiling - baseline.PrecisionAt5Ceiling, current.SuccessAt5 - baseline.SuccessAt5,
        current.DistractorsAboveRelevant - baseline.DistractorsAboveRelevant);
}
