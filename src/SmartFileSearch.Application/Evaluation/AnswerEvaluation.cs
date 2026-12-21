using System.Diagnostics;
using System.Text.Json.Serialization;
using SmartFileSearch.Application.Answers;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Answers;
using SmartFileSearch.Search.Evaluation;

namespace SmartFileSearch.Application.Evaluation;

internal sealed record AnswerEvaluationCase(string Id, string Document, string Question, string[] Support,
    AnswerOutcome? Expected = null, bool AllowRefusal = false);
internal sealed record AnswerEvaluationSet(string Corpus, AnswerEvaluationCase[] Cases);
internal sealed record AnswerCaseMeasurement(string Id, bool ExpectedNoAnswer, bool Supported, bool NoAnswer,
    int InvalidCitations, double TotalMs, double GenerationMs, double? FirstTextMs, string Outcome, bool ExpectedPartial,
    int ValidCitations, bool Unverified, int CitationsBeforeFilter, bool? PartialOrRefusalPassed, bool MultiSentence);
internal sealed record AnswerBackendMeasurement(string Backend, int Questions, int ExpectedAnswers,
    int ExpectedNoAnswers, double SupportedRate, double CorrectNoAnswerRate, double InvalidCitationRate,
    double P50Ms, double P95Ms, double GenerationP50Ms, double GenerationP95Ms, double WarmupMs,
    long PeakWorkingSetBytes, AnswerCaseMeasurement[] Cases, int ExpectedPartials, double PartialRate,
    int FalsePartials, double FalsePartialRate);
internal sealed record AnswerEvaluationReport(int SchemaVersion, long PeakWorkingSetBytes,
    AnswerBackendMeasurement[] Backends, string AnswerLength)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AnswerBackendMeasurement[]? ComparisonBackends { get; init; }
}

internal static class AnswerEvaluation
{
    public static async Task<AnswerEvaluationReport> RunAsync(string input, string modelPath, string fontPath,
        string? embeddingModel, string? comparisonModel, AnswerBackend? selectedBackend, AnswerLength length, IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var set = await EvaluationFiles.ReadAsync<AnswerEvaluationSet>(input, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(set.Corpus) || set.Cases is not { Length: > 0 })
        {
            throw new EvaluationDataException("Answer evaluation requires a corpus and questions.");
        }

        string directory = Path.GetDirectoryName(Path.GetFullPath(input))!;
        var files = await EvaluationFiles.LoadAsync(Path.GetFullPath(set.Corpus, directory), cancellationToken)
            .ConfigureAwait(false);
        var documents = files.Documents.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        if (set.Cases.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id) || !identifiers.Add(item.Id) ||
            string.IsNullOrWhiteSpace(item.Document) || !documents.ContainsKey(item.Document) ||
            string.IsNullOrWhiteSpace(item.Question) || item.Support is null || item.Support.Any(string.IsNullOrWhiteSpace) ||
            item.AllowRefusal && item.Expected != AnswerOutcome.Partial ||
            item.Expected is not null && (item.Support.Length == 0
                ? item.Expected != AnswerOutcome.NoAnswer
                : item.Expected is not (AnswerOutcome.Completed or AnswerOutcome.Partial))))
        {
            throw new EvaluationDataException("Answer evaluation has invalid questions or supporting references.");
        }

        using var workspace = new EvaluationWorkspace();
        string index = Path.Combine(workspace.Path, "index");
        var indexed = new Dictionary<string, Guid>(StringComparer.Ordinal);
        using (var library = new LocalSearchLibrary(index, null, embeddingModelPath: embeddingModel,
            enableSemanticSearch: embeddingModel is not null))
        {
            foreach (string id in set.Cases.Select(item => item.Document).Distinct(StringComparer.Ordinal))
            {
                string path = await CorpusEvaluation.PrepareSourceAsync(documents[id], files.Directory, workspace.Path,
                    indexed.Count, fontPath, cancellationToken).ConfigureAwait(false);
                var outcome = await library.Indexing.IndexAsync(path, new() { BuildSemanticIndex = embeddingModel is not null },
                    null, cancellationToken).ConfigureAwait(false);
                var result = outcome.ToResult();
                if (embeddingModel is not null)
                {
                    await CorpusEvaluation.RequireVectorsAsync(outcome, result.Document, cancellationToken).ConfigureAwait(false);
                }

                indexed.Add(id, result.Document.DocumentId);
            }
        }

        using var process = Process.GetCurrentProcess();
        var backends = await MeasureModelAsync(modelPath).ConfigureAwait(false);
        var comparison = comparisonModel is null ? null : await MeasureModelAsync(comparisonModel).ConfigureAwait(false);
        process.Refresh();
        return new(2, process.PeakWorkingSet64, backends, length.ToString()) { ComparisonBackends = comparison };

        async Task<AnswerBackendMeasurement[]> MeasureModelAsync(string answerModel)
        {
            var first = await MeasureAsync(answerModel, selectedBackend == AnswerBackend.Cpu).ConfigureAwait(false);
            return selectedBackend is not null || first.Backend == nameof(AnswerBackend.Cpu)
                ? [first] : [first, await MeasureAsync(answerModel, cpuOnly: true).ConfigureAwait(false)];
        }

        async Task<AnswerBackendMeasurement> MeasureAsync(string answerModel, bool cpuOnly)
        {
            using var library = new LocalSearchLibrary(index, null, answerModel, cpuOnly, embeddingModel,
                enableSemanticSearch: embeddingModel is not null);
            if (embeddingModel is not null &&
                (library.EmbeddingGenerator.Inspect().ModelId is not string modelId ||
                    await library.EmbeddingGenerator.EmbedQueryAsync(modelId, "warmup", cancellationToken)
                        .ConfigureAwait(false) is null))
            {
                throw new EvaluationDataException("The embedding model could not generate a vector.");
            }
            var model = await library.Answers.GetModelInfoAsync(cancellationToken).ConfigureAwait(false);
            if (model.Status != ModelStatus.Ready)
            {
                throw new EvaluationDataException($"Answer model status is {model.Status}.");
            }

            long warmupStart = Stopwatch.GetTimestamp();
            await foreach (var _ in library.AnswerGenerator.GenerateAsync(_ => null, maxThreads: 0, cancellationToken)
                .ConfigureAwait(false))
            {
                // A null prompt loads the weights and allocates the reusable context without generating text.
            }
            double warmupMs = Stopwatch.GetElapsedTime(warmupStart).TotalMilliseconds;
            model = await library.Answers.GetModelInfoAsync(cancellationToken).ConfigureAwait(false);
            var backend = model.Backend;
            var requiredBackend = cpuOnly ? AnswerBackend.Cpu : selectedBackend;
            if (backend is null || requiredBackend is { } required && backend != required)
            {
                throw new EvaluationDataException($"Requested answer backend {requiredBackend} is unavailable.");
            }

            var cases = new List<AnswerCaseMeasurement>(set.Cases.Length);
            foreach (var item in set.Cases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(FormattableString.Invariant($"Answer evaluation {cases.Count + 1}/{set.Cases.Length}"));
                AnswerResult? answer = null;
                await foreach (var update in library.Answers.AskAsync(indexed[item.Document], item.Question, SearchSensitivity.Medium, length, cancellationToken)
                    .ConfigureAwait(false))
                {
                    answer = update.Result ?? answer;
                }

                if (answer is null || answer.Outcome is not (AnswerOutcome.Completed or AnswerOutcome.Partial or AnswerOutcome.NoAnswer))
                {
                    throw new InvalidOperationException("The answer evaluation could not generate a result.");
                }

                cases.Add(MeasureCase(item, answer));
            }

            process.Refresh();
            return Summarize(backend.Value, [.. cases], warmupMs, process.PeakWorkingSet64);
        }
    }

    internal static AnswerCaseMeasurement MeasureCase(AnswerEvaluationCase item, AnswerResult answer)
    {
        bool supported = !answer.NoAnswer && item.Support.Length > 0 && answer.Citations.Any(citation =>
            item.Support.Any(anchor => AnchorScoring.NormalizeAnchor(citation.Source.Text)
                .Contains(AnchorScoring.NormalizeAnchor(anchor), StringComparison.Ordinal)));
        bool? partialOrRefusalPassed = item.AllowRefusal && item.Expected == AnswerOutcome.Partial
            ? answer.NoAnswer || answer.Outcome == AnswerOutcome.Partial && supported : null;
        return new(item.Id, item.Support.Length == 0, supported, answer.NoAnswer, answer.InvalidCitationCount,
            (answer.Timings.Search + answer.Timings.Generation).TotalMilliseconds, answer.Timings.Generation.TotalMilliseconds,
            answer.Timings.FirstText?.TotalMilliseconds, answer.Outcome.ToString(), item.Expected == AnswerOutcome.Partial,
            answer.Citations.Length, answer.Unverified, answer.CitationsBeforeFilter, partialOrRefusalPassed,
            AnswerText.Sentences(answer.Text).Skip(1).Any());
    }

    internal static AnswerBackendMeasurement Summarize(AnswerBackend backend, AnswerCaseMeasurement[] cases,
        double warmupMs, long peakWorkingSetBytes)
    {
        var durations = cases.Select(item => item.TotalMs).Order().ToArray();
        var generation = cases.Where(item => item.GenerationMs > 0).Select(item => item.GenerationMs).Order().ToArray();
        int noAnswers = cases.Count(item => item.ExpectedNoAnswer);
        int partials = cases.Count(item => item.ExpectedPartial && item.PartialOrRefusalPassed is null);
        int answers = cases.Count(item => !item.ExpectedPartial && !item.ExpectedNoAnswer);
        int falsePartials = cases.Count(item => item.ExpectedNoAnswer && item.Outcome == nameof(AnswerOutcome.Partial));
        return new(backend.ToString(), cases.Length, answers, noAnswers,
            Rate(cases.Count(item => !item.ExpectedPartial && item.Supported), answers),
            Rate(cases.Count(item => item.ExpectedNoAnswer && item.NoAnswer), noAnswers),
            Rate(cases.Count(item => item.InvalidCitations > 0), cases.Length),
            Percentile(durations, .50), Percentile(durations, .95),
            Percentile(generation, .50), Percentile(generation, .95), warmupMs, peakWorkingSetBytes, cases,
            partials, Rate(cases.Count(item => item.ExpectedPartial && item.PartialOrRefusalPassed is null && item.Supported), partials),
            falsePartials, Rate(falsePartials, noAnswers));
    }

    private static double Rate(int numerator, int denominator) => denominator == 0 ? 0 : (double)numerator / denominator;

    private static double Percentile(double[] sorted, double percentile) =>
        sorted.Length == 0 ? 0 : sorted[(int)Math.Ceiling(sorted.Length * percentile) - 1];
}
