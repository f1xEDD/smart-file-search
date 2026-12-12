using System.Diagnostics;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Application.Evaluation;

public sealed record BenchmarkReport(int? PageCount, int FragmentCount, int QueryCount, int AnsweredQueries,
    double ExtractionMs, double IndexingMs, double TotalBuildMs, double SearchP50Ms, double SearchP95Ms,
    double SearchMaxMs, long PeakWorkingSetBytes, long IndexBytes, long ExtractedTextBytes, double IndexToTextRatio,
    int? MarkerPageStart, int? MarkerPageEnd);

public static class PdfBenchmark
{
    private static readonly string[] QueryTemplates =
    [
        "harbor basin depth", "mooring sensor archive", "cable sleeve tidal readings",
        "\"valve position\" ballast", "sonar pulse reef"
    ];

    public static async Task<BenchmarkReport> RunAsync(string? path, IReadOnlyList<string> queries, string fontPath,
        IProgress<IndexingProgress>? progress, CancellationToken cancellationToken)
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
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await EvaluationPdf.GenerateFromSourceAsync(path, CorpusLayout.Plain, pdf, fontPath, cancellationToken)
                    .ConfigureAwait(false);
            }
            path = pdf;
        }

        using var library = new LocalSearchLibrary(Path.Combine(workspace.Path, "index"));
        var (build, peakWorkingSet) = await MeasureBuildAsync(library, path!, progress, cancellationToken)
            .ConfigureAwait(false);
        Guid id = build.Document.DocumentId;

        // Warm the reader, analyzers and thesaurus through the same Smart search entry point.
        await library.Search.SearchAsync(id, new SearchQuery(queries[0]), cancellationToken).ConfigureAwait(false);
        var samples = new List<double>(queries.Count);
        foreach (string query in queries)
        {
            long start = Stopwatch.GetTimestamp();
            var response = await library.Search.SearchAsync(id, new SearchQuery(query), cancellationToken)
                .ConfigureAwait(false);
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (!response.NoRelevantResults)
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
        return new BenchmarkReport(build.Document.Metadata.PageCount, stats.FragmentCount, queries.Count, samples.Count,
            build.Extraction.TotalMilliseconds, (build.Total - build.Extraction).TotalMilliseconds,
            build.Total.TotalMilliseconds, Percentile(samples, 0.50), Percentile(samples, 0.95), samples.Count == 0 ? 0 : samples[^1],
            peakWorkingSet, stats.IndexSizeBytes, build.ExtractedTextBytes,
            stats.IndexSizeBytes / (double)build.ExtractedTextBytes, marker?.Location.PageStart, marker?.Location.PageEnd);
    }

    public static string[] DefaultQueries() =>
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
            build = await library.Indexer.IndexAsync(path, false, progress, cancellationToken).ConfigureAwait(false);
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

