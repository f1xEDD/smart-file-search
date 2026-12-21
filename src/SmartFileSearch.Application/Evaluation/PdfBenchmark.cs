using System.Diagnostics;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Application.Evaluation;

public sealed record BenchmarkReport(int? PageCount, int FragmentCount, int QueryCount, int AnsweredQueries,
    double ExtractionMs, double IndexingMs, double TotalBuildMs, double SearchP50Ms, double SearchP95Ms,
    double SearchMaxMs, long PeakWorkingSetBytes, long IndexBytes, long ExtractedTextBytes, double IndexToTextRatio,
    int? MarkerPageStart, int? MarkerPageEnd)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SemanticBenchmark? Semantic { get; init; }
}

public sealed record SemanticBenchmark(string Backend, double BuildMs, long DiskBytes, long MemoryBytes, int EmbeddedFragments);

public static class PdfBenchmark
{
    private static readonly string[] QueryTemplates =
    [
        "harbor basin depth", "mooring sensor archive", "cable sleeve tidal readings",
        "\"valve position\" ballast", "sonar pulse reef"
    ];

    public static Task<BenchmarkReport> RunAsync(string? path, IReadOnlyList<string> queries, string fontPath,
        IProgress<IndexingProgress>? progress, CancellationToken cancellationToken) =>
        RunAsync(path, queries, fontPath, null, false, progress, cancellationToken);

    internal static async Task<BenchmarkReport> RunAsync(string? path, IReadOnlyList<string> queries, string fontPath,
        string? embeddingModel, bool embeddingCpuOnly, IProgress<IndexingProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(queries);
        if (queries.Count == 0 || queries.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("Supply at least one nonempty benchmark query.", nameof(queries));
        }

        using var workspace = new EvaluationWorkspace();
        bool generated = path is null || Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);
        if (generated)
        {
            string pdf = Path.Combine(workspace.Path, "coastal-station.pdf");
            if (path is null)
            {
                await EvaluationPdf.GenerateLargeAsync(pdf, EvaluationPdf.DefaultPages, EvaluationPdf.DefaultSeed, fontPath,
                    embeddingModel is not null, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var recipe = await EvaluationFiles.ReadAsync<EvaluationPdf.GeneratedPdfSettings>(path, cancellationToken).ConfigureAwait(false);
                if (recipe.Pages <= 0)
                {
                    throw new EvaluationDataException("Page count must be positive.");
                }

                await EvaluationPdf.GenerateLargeAsync(pdf, recipe.Pages, recipe.Seed, fontPath, embeddingModel is not null,
                    cancellationToken).ConfigureAwait(false);
            }
            path = pdf;
        }

        using var library = new LocalSearchLibrary(Path.Combine(workspace.Path, "index"), null,
            embeddingModelPath: embeddingModel, embeddingCpuOnly: embeddingCpuOnly, enableSemanticSearch: embeddingModel is not null);
        var (build, peakWorkingSet) = await MeasureBuildAsync(library, path!, progress, cancellationToken)
            .ConfigureAwait(false);
        Guid id = build.Document.DocumentId;
        SemanticBenchmark? semantic = null;
        if (embeddingModel is not null)
        {
            var outcome = await library.Indexing.IndexAsync(path!, new(), null, cancellationToken).ConfigureAwait(false);
            var vectors = await CorpusEvaluation.RequireVectorsAsync(outcome, build.Document, cancellationToken).ConfigureAwait(false);
            semantic = new(library.EmbeddingGenerator.Inspect().Backend?.ToString() ??
                throw new EvaluationDataException("The embedding backend is unavailable."),
                vectors.BuildTime.TotalMilliseconds, vectors.StoredVectorBytes, vectors.InMemoryVectorBytes, vectors.EmbeddedFragments);
            using var process = Process.GetCurrentProcess();
            peakWorkingSet = Math.Max(peakWorkingSet, process.PeakWorkingSet64);
        }

        // Warm the reader, analyzers and thesaurus through the same Smart search entry point.
        await library.Search.SearchAsync(id, new SearchQuery(queries[0]), cancellationToken).ConfigureAwait(false);
        var samples = new List<double>(queries.Count);
        int answered = 0;
        foreach (string query in queries)
        {
            long start = Stopwatch.GetTimestamp();
            var response = await library.Search.SearchAsync(id, new SearchQuery(query), cancellationToken)
                .ConfigureAwait(false);
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (!response.NoRelevantResults)
            {
                answered++;
            }

            if (embeddingModel is not null || !response.NoRelevantResults)
            {
                samples.Add(elapsed);
            }
        }

        SearchResult? marker = null;
        if (generated)
        {
            var response = await library.Search.SearchAsync(id,
                new SearchQuery($"\"{EvaluationPdf.Marker}\"", SearchMode.Exact), cancellationToken).ConfigureAwait(false);
            marker = response.Results.FirstOrDefault();
        }

        samples.Sort();
        var stats = build.Document.Stats!;
        return new BenchmarkReport(build.Document.Metadata.PageCount, stats.FragmentCount, queries.Count, answered,
            build.Extraction.TotalMilliseconds, (build.Total - build.Extraction).TotalMilliseconds,
            build.Total.TotalMilliseconds, Percentile(samples, 0.50), Percentile(samples, 0.95), samples.Count == 0 ? 0 : samples[^1],
            peakWorkingSet, stats.IndexSizeBytes, build.ExtractedTextBytes,
            stats.IndexSizeBytes / (double)build.ExtractedTextBytes, marker?.Location.PageStart, marker?.Location.PageEnd)
            { Semantic = semantic };
    }

    public static string[] DefaultQueries() => DefaultQueries(false);

    internal static string[] DefaultQueries(bool semantic) => semantic
        ? [.. Enumerable.Range(0, 10).SelectMany(_ => QueryTemplates.Select(phrase => phrase.Replace("\"", "", StringComparison.Ordinal)))] :
        (from phrase in QueryTemplates
         from code in Enumerable.Range(4100, 10)
         select FormattableString.Invariant($"{phrase} SON-{code}")).ToArray();

    private static async Task<(DocumentIndexingResult Build, long PeakWorkingSet)> MeasureBuildAsync(
        LocalSearchLibrary library, string path, IProgress<IndexingProgress>? progress, CancellationToken cancellationToken)
    {
        using var process = Process.GetCurrentProcess();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        process.Refresh();
        long peak = process.WorkingSet64;
        var sampling = SampleWorkingSetAsync();
        DocumentIndexingResult build;
        try
        {
            var indexed = await library.Indexing.IndexAsync(path, new()
                { RawProgress = progress, BuildSemanticIndex = false }, null, cancellationToken).ConfigureAwait(false);
            build = indexed.ToResult();
        }
        finally
        {
            timer.Dispose();
            await sampling.ConfigureAwait(false);
        }
        return (build, peak);

        async Task SampleWorkingSetAsync()
        {
            while (await timer.WaitForNextTickAsync(CancellationToken.None).ConfigureAwait(false))
            {
                Sample();
            }
            Sample();
        }

        void Sample()
        {
            process.Refresh();
            peak = Math.Max(peak, process.WorkingSet64);
        }
    }

    private static double Percentile(List<double> sorted, double percentile) =>
        sorted.Count == 0 ? 0 : sorted[(int)Math.Ceiling(sorted.Count * percentile) - 1];
}

