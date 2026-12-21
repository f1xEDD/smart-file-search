using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Search.Evaluation;

using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Application.Evaluation;

public static class CorpusEvaluation
{
    private const int ReportDepth = 20;

    public static Task<EvaluationReport> EvaluateAsync(string manifestPath, string fontPath,
        IProgress<string>? progress, CancellationToken cancellationToken) =>
        EvaluateAsync(manifestPath, fontPath, null, false, null, null, progress, cancellationToken);

    internal static async Task<EvaluationReport> EvaluateAsync(string manifestPath, string fontPath,
        string? embeddingModel, bool embeddingCpuOnly, string? rerankModel, string? heldOutPath, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var files = await EvaluationFiles.LoadAsync(manifestPath, embeddingModel is not null, cancellationToken).ConfigureAwait(false);
        using var workspace = new EvaluationWorkspace();
        using var library = new LocalSearchLibrary(Path.Combine(workspace.Path, "index"), null,
            embeddingModelPath: embeddingModel, embeddingCpuOnly: embeddingCpuOnly, enableSemanticSearch: embeddingModel is not null,
            rerankModelPath: rerankModel);
        var embeddingBuilds = new List<SemanticIndexOutcome>();
        var searchTimes = new List<double>();
        var documents = new List<DocumentMeasurement>();
        var indexedIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (CorpusDocument doc in files.Documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"Preparing {doc.Id}");
            string path = await PrepareSourceAsync(doc, files.Directory, workspace.Path, documents.Count, fontPath,
                cancellationToken).ConfigureAwait(false);
            var outcome = await library.Indexing.IndexAsync(path, new() { BuildSemanticIndex = embeddingModel is not null },
                null, cancellationToken).ConfigureAwait(false);
            var indexed = outcome.ToResult();
            if (embeddingModel is not null)
            {
                embeddingBuilds.Add(await RequireVectorsAsync(outcome, indexed.Document, cancellationToken).ConfigureAwait(false));
            }
            if (indexed.Document.Format != doc.Format)
            {
                throw new EvaluationDataException($"Corpus document '{doc.Id}' is {indexed.Document.Format}, expected {doc.Format}.");
            }

            Guid id = indexed.Document.DocumentId;
            int count = indexed.Document.Stats!.FragmentCount;
            var validation = await ValidateJudgmentsAsync(library, id, count, files.Queries.Where(query => query.Doc == doc.Id),
                cancellationToken).ConfigureAwait(false);
            string? hash = null;
            if (doc.Format == FileFormat.Pdf)
            {
                await using var stream = File.OpenRead(path);
                hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            }

            indexedIds.Add(doc.Id, id);
            documents.Add(new DocumentMeasurement(doc.Id, indexed.Document.Metadata.PageCount, count, hash,
                validation.SectionsWithMultipleFragments, validation.ContrastQueries, FormatName(doc.Format)));
        }

        var results = new List<QueryReport>();
        foreach (EvaluationQuery query in files.Queries)
        {
            var request = new SearchQuery(query.Text, query.Mode, query.Sensitivity, ReportDepth);
            bool expectedNoAnswer = query.Judgments.Length == 0;
            if (expectedNoAnswer)
            {
                var unexpectedDocuments = new List<string>();
                foreach (var doc in documents)
                {
                    var response = await SearchAsync(indexedIds[doc.Id], request, cancellationToken)
                        .ConfigureAwait(false);
                    if (!response.NoRelevantResults)
                    {
                        unexpectedDocuments.Add(doc.Id);
                    }
                }

                results.Add(new QueryReport(query.Id, query.Class, query.Doc, true, unexpectedDocuments.Count == 0,
                    AnchorScoring.Score([], query.Judgments), [], [.. unexpectedDocuments]));
                continue;
            }

            var target = await SearchAsync(indexedIds[query.Doc], request, cancellationToken)
                .ConfigureAwait(false);
            RankedExcerpt[] ranked = [.. target.Results.Select(hit => new RankedExcerpt(query.Doc, hit.Text))];
            results.Add(new QueryReport(query.Id, query.Class, query.Doc, false, target.NoRelevantResults,
                AnchorScoring.Score(ranked, query.Judgments), [.. target.Results.Select(hit => hit.Score)], []));
        }

        var classes = new SortedDictionary<string, MeasurementSummary>(StringComparer.Ordinal);
        foreach (var group in results.GroupBy(item => item.Class, StringComparer.Ordinal))
        {
            classes.Add(group.Key, Summarize(group));
        }

        var formatsById = documents.ToDictionary(doc => doc.Id, doc => doc.Format, StringComparer.Ordinal);
        var formats = new SortedDictionary<string, MeasurementSummary>(StringComparer.Ordinal);
        foreach (var group in results.GroupBy(item => formatsById[item.Doc], StringComparer.Ordinal))
        {
            formats.Add(group.Key, Summarize(group));
        }

        var report = new EvaluationReport(Summarize(results), classes, [.. results], [.. documents], formats);
        if (embeddingModel is null)
        {
            return report;
        }

        HeldOutMeasurement? heldOut = null;
        if (heldOutPath is not null)
        {
            var questions = await EvaluationFiles.ReadAsync<string[]>(heldOutPath, cancellationToken).ConfigureAwait(false);
            int highPairs = 0, mediumPairs = 0;
            int high = 0, medium = 0, low = 0, lexical = 0;
            foreach (string question in questions)
            foreach (var doc in documents)
            {
                var response = await library.Search.SearchAsync(indexedIds[doc.Id], new SearchQuery(question),
                    cancellationToken).ConfigureAwait(false);
                if (response.Results.Any(hit => hit.RelevanceTier == RelevanceTier.High)) highPairs++;
                if (response.Results.Any(hit => hit.RelevanceTier == RelevanceTier.Medium)) mediumPairs++;
                high += response.Results.Count(hit => hit.RelevanceTier == RelevanceTier.High);
                medium += response.Results.Count(hit => hit.RelevanceTier == RelevanceTier.Medium);
                low += response.Results.Count(hit => hit.RelevanceTier == RelevanceTier.Low);
                lexical += response.Results.Count(hit => !hit.SemanticOnly);
            }

            heldOut = new(questions.Length, documents.Count, high, medium, low, lexical)
            {
                HighPairs = highPairs, MediumPairs = mediumPairs
            };
        }

        using var process = Process.GetCurrentProcess();
        searchTimes.Sort();
        string backend = library.EmbeddingGenerator.Inspect().Backend?.ToString() ??
            throw new EvaluationDataException("The embedding backend is unavailable.");
        return report with
        {
            HeldOut = heldOut,
            Embedding = new(backend, embeddingBuilds.Sum(build => build.BuildTime.TotalMilliseconds),
                searchTimes[(int)Math.Ceiling(searchTimes.Count * 0.95) - 1], process.PeakWorkingSet64,
                embeddingBuilds.Sum(build => build.StoredVectorBytes), embeddingBuilds.Max(build => build.InMemoryVectorBytes))
        };

        async Task<SearchResponse> SearchAsync(Guid documentId, SearchQuery query, CancellationToken token)
        {
            long start = Stopwatch.GetTimestamp();
            var response = await library.Search.SearchAsync(documentId, query, token).ConfigureAwait(false);
            if (embeddingModel is not null && query.Mode == SearchMode.Smart)
            {
                searchTimes.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }

            return response;
        }
    }

    internal static async Task<SemanticIndexOutcome> RequireVectorsAsync(IndexingOutcome outcome, DocumentRecord document,
        CancellationToken cancellationToken)
    {
        if (document.Stats?.FragmentCount == 0)
        {
            return new(true, TimeSpan.Zero, 0, 0);
        }

        if (outcome.SemanticIndex is not { } work ||
            await work.WaitAsync(cancellationToken).ConfigureAwait(false) is not { Ready: true } result)
        {
            throw new EvaluationDataException("Semantic indexing did not finish. Check the embedding model and backend.");
        }

        return result;
    }

    internal static async Task<string> PrepareSourceAsync(CorpusDocument doc, string directory, string workspace,
        int ordinal, string fontPath, CancellationToken cancellationToken)
    {
        string source = EvaluationFiles.RequireLocalInputFile(doc.Source, directory);
        string extension = Path.GetExtension(source);
        string destination = Path.Combine(workspace, FormattableString.Invariant($"{ordinal}.{FormatName(doc.Format)}"));
        if (doc.Format == FileFormat.Pdf && !extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            await EvaluationPdf.GenerateFromSourceAsync(source, doc.Layout, destination, fontPath, cancellationToken)
                .ConfigureAwait(false);
            return destination;
        }

        if (doc.Format == FileFormat.Docx && extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            await EvaluationDocx.GenerateAsync(source, destination, cancellationToken).ConfigureAwait(false);
            return destination;
        }

        if (doc.Encoding is { } encoding)
        {
            Encoding target = encoding == CorpusTextEncoding.Windows1251
                ? CodePagesEncodingProvider.Instance.GetEncoding(1251, EncoderFallback.ExceptionFallback,
                    DecoderFallback.ExceptionFallback)!
                : Encoding.Unicode;
            using var input = new StreamReader(source);
            await using var output = new StreamWriter(destination, false, target) { NewLine = "\n" };
            while (await input.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                await output.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
            }

            return destination;
        }

        return source;
    }

    private static string FormatName(FileFormat format) => format == FileFormat.Markdown
        ? "md" : format.ToString().ToLowerInvariant();

    private static async Task<(int SectionsWithMultipleFragments, string[] ContrastQueries)> ValidateJudgmentsAsync(
        LocalSearchLibrary library, Guid id, int count, IEnumerable<EvaluationQuery> queries, CancellationToken cancellationToken)
    {
        var pending = queries.Where(query => query.Judgments.Length > 0)
            .Select(query => new JudgmentValidation(query)).ToArray();
        var sections = new Dictionary<string, int>(StringComparer.Ordinal);
        int maxMergedChars = new ChunkingOptions().MaxChars;
        double dedupOverlap = new SearchOptions().DedupOverlap;
        Fragment? previous = null;
        for (int fragmentId = 0; fragmentId < count; fragmentId++)
        {
            var fragment = await library.GetFragmentAsync(id, fragmentId, cancellationToken).ConfigureAwait(false) ??
                throw new InvalidDataException($"Missing indexed fragment {fragmentId} for document {id}.");
            string section = string.Join('\n', fragment.SectionPath.Headings);
            if (section.Length > 0)
            {
                sections[section] = sections.GetValueOrDefault(section) + 1;
            }

            string text = AnchorScoring.NormalizeAnchor(fragment.Text);
            string? mergedText = previous is null ? null : MergeableText(previous, fragment, maxMergedChars, dedupOverlap);
            foreach (var query in pending)
            {
                query.CheckFragment(text, $"fragment {fragmentId}", section);
                if (mergedText is not null)
                {
                    query.CheckMergedPair(mergedText, $"merged fragments {previous!.FragmentId} and {fragmentId}");
                }
            }

            previous = fragment;
        }

        foreach (var query in pending)
        {
            query.CheckAllFound();
        }

        return (sections.Values.Count(fragments => fragments >= 2),
            [.. pending.Where(query => query.HasSameSectionContrast).Select(query => query.Id)]);
    }

    // Check every pair the assembler could join when both fragments survive ranking.
    private static string? MergeableText(Fragment left, Fragment right, int maxMergedChars, double dedupOverlap)
    {
        long overlap = Math.Min(left.Location.CharEnd, right.Location.CharEnd) - right.Location.CharStart;
        long end = Math.Max(left.Location.CharEnd, right.Location.CharEnd);
        if (left.NextId != right.FragmentId || right.Location.CharStart < left.Location.CharStart ||
            overlap < 0 || overlap > Math.Min(left.Text.Length, right.Text.Length) * dedupOverlap ||
            end - left.Location.CharStart > maxMergedChars)
        {
            return null;
        }

        int suffix = (int)(end - left.Location.CharEnd);
        return AnchorScoring.NormalizeAnchor(string.Concat(left.Text.AsSpan(), right.Text.AsSpan(right.Text.Length - suffix)));
    }

    private sealed class JudgmentValidation(EvaluationQuery query)
    {
        private readonly (Judgment Judgment, string Normalized)[] _anchors = [.. query.Judgments
            .Select(judgment => (judgment, AnchorScoring.NormalizeAnchor(judgment.Anchor)))];
        private readonly HashSet<Judgment> _found = [];
        private readonly HashSet<string> _answerSections = new(StringComparer.Ordinal);
        private readonly HashSet<string> _distractorSections = new(StringComparer.Ordinal);

        public string Id => query.Id;
        public bool HasSameSectionContrast => _answerSections.Overlaps(_distractorSections);

        public void CheckFragment(string text, string unit, string section)
        {
            if (FindOnlyJudgment(text, unit) is { } judgment)
            {
                _found.Add(judgment);
                if (section.Length > 0)
                {
                    if (judgment.Grade == 0)
                    {
                        _distractorSections.Add(section);
                    }
                    else if (judgment.Grade == 3)
                    {
                        _answerSections.Add(section);
                    }
                }
            }
        }

        public void CheckMergedPair(string text, string unit) => FindOnlyJudgment(text, unit);

        public void CheckAllFound()
        {
            if (_anchors.Any(anchor => !_found.Contains(anchor.Judgment)))
            {
                throw new EvaluationDataException(
                    $"Query '{Id}': a judgment anchor was not found in any indexed fragment.");
            }
        }

        private Judgment? FindOnlyJudgment(string text, string unit)
        {
            Judgment? first = null;
            foreach (var (judgment, normalized) in _anchors)
            {
                if (!text.Contains(normalized, StringComparison.Ordinal))
                {
                    continue;
                }

                if (first is not null)
                {
                    string guidance = (first.Grade == 0) != (judgment.Grade == 0)
                        ? "Move the distractor to a separate, non-mergeable fragment."
                        : "Merge these judgments at their highest grade.";
                    throw new EvaluationDataException(
                        $"Query '{Id}': {unit} contains multiple judgment anchors. {guidance}");
                }

                first = judgment;
            }

            return first;
        }
    }

    private static MeasurementSummary Summarize(IEnumerable<QueryReport> queries)
    {
        var answerable = queries.Where(item => !item.ExpectedNoAnswer).Select(item => item.Measurement).ToArray();
        var noAnswer = queries.Where(item => item.ExpectedNoAnswer).ToArray();
        return new MeasurementSummary(answerable.Length, noAnswer.Length,
            QualityMetrics.Mean(answerable.Select(item => item.Metrics)),
            noAnswer.Length == 0 ? null : noAnswer.Count(item => item.NoRelevantResults) / (double)noAnswer.Length,
            answerable.Length == 0 ? null : answerable.Average(item => item.PrecisionAt5Ceiling),
            answerable.Length == 0 ? null : answerable.Count(item => item.SuccessAt5) / (double)answerable.Length,
            answerable.Count(item => item.DistractorAboveRelevant));
    }
}



