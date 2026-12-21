using System.Text.RegularExpressions;
using SmartFileSearch.Application.Evaluation;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Search.Evaluation;
using UglyToad.PdfPig;
using Xunit;
using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.SearchQualityTests;

public sealed class CorpusQualityTests(ITestOutputHelper output)
{
    private static readonly string QualityDirectory = Path.Combine(AppContext.BaseDirectory, "quality");
    private static readonly string FontPath = Path.Combine(AppContext.BaseDirectory, "fixtures", "fonts", "DejaVuSans.ttf");
    private static readonly string[] RequiredClasses =
    [
        "exact", "morph", "typo", "synonym", "word-order", "natural-question",
        "phrase", "negation", "technical-id-number", "no-answer", "different-meaning"
    ];

    [Fact]
    [Trait("AC", "AC-S1")]
    public async Task ParaphraseFixture_ContainsBilingualCasesAndDisjointContentWords()
    {
        var token = TestContext.Current.CancellationToken;
        using var document = System.Text.Json.JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(QualityDirectory, "paraphrases.json"), token));
        var fixture = document.RootElement;
        var queries = fixture.GetProperty("queries").EnumerateArray().ToArray();
        var ordinary = queries.Where(query => query.GetProperty("class").GetString() == "paraphrase").ToArray();
        var hard = queries.Where(query => query.GetProperty("class").GetString() == "hard-paraphrase").ToArray();
        Assert.True(ordinary.Length >= 15);
        Assert.True(hard.Length >= 8);
        Assert.Equal(queries.Length, ordinary.Length + hard.Length);
        Assert.Equal([8, 8], ordinary.GroupBy(query => query.GetProperty("doc").GetString()).Select(group => group.Count()));
        Assert.Equal([4, 4, 4, 4], hard.GroupBy(query => query.GetProperty("doc").GetString()).Select(group => group.Count()));
        var sectionsByDocument = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var source in fixture.GetProperty("documents").EnumerateArray())
        {
            string path = Path.Combine(QualityDirectory, source.GetProperty("source").GetString()!);
            string text = await File.ReadAllTextAsync(path, token);
            sectionsByDocument.Add(source.GetProperty("id").GetString()!, Regex.Split(text, @"(?m)^# "));
        }

        var stopwords = new HashSet<string>(["a", "an", "the", "for", "i", "do", "to", "in", "с", "в", "и", "у"]);
        foreach (var query in queries)
        {
            string anchor = Assert.Single(query.GetProperty("judgments").EnumerateArray())
                .GetProperty("anchor").GetString()!;
            string[] sections = sectionsByDocument[query.GetProperty("doc").GetString()!];
            string target = Assert.Single(sections, section => section.Contains(anchor, StringComparison.Ordinal));
            var queryWords = Words(query.GetProperty("text").GetString()!);
            var overlap = queryWords.Intersect(Words(target));
            if (query.GetProperty("doc").GetString()!.StartsWith("mixed-", StringComparison.Ordinal))
            {
                string common = Assert.Single(overlap);
                Assert.InRange(sections.Count(section => Words(section).Contains(common)), 19, 21);
                Assert.InRange(sections.Count(section => Words(section).Any(word => word is "card" or "карточку")), 15, 21);
            }
            else
            {
                Assert.Empty(overlap);
            }
        }

        string directory = Directory.CreateTempSubdirectory("sfs-distractors-").FullName;
        try
        {
            using var library = new LocalSearchLibrary(directory);
            foreach (var group in hard.GroupBy(query => query.GetProperty("doc").GetString()))
            {
                string path = Path.Combine(QualityDirectory, "docs", group.Key + ".md");
                var indexed = await library.Indexer.IndexAsync(path, new() { BuildSemanticIndex = false }, null, token);
                foreach (var query in group)
                {
                    var lexical = await library.Search.SearchAsync(indexed.Document!.DocumentId,
                        new(query.GetProperty("text").GetString()!), token);
                    Assert.True(lexical.Results.Length >= 10, query.GetProperty("id").GetString());
                    var anchor = query.GetProperty("judgments")[0].GetProperty("anchor").GetString()!;
                    if (!group.Key!.StartsWith("mixed-", StringComparison.Ordinal))
                    {
                        Assert.DoesNotContain(lexical.Results, hit => hit.Text.Contains(anchor, StringComparison.Ordinal));
                    }
                }
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        IEnumerable<string> Words(string text) => Regex.Matches(text.ToLowerInvariant(), @"\p{L}+")
            .Select(match => match.Value).Where(word => !stopwords.Contains(word));
    }

    [Fact]
    [Trait("AC", "AC-17")]
    [Trait("AC", "AC-01")]
    public async Task EvaluateAsync_QualityCorpus_ReportsSpecTargetsAndStaysWithinBaseline()
    {
        var token = TestContext.Current.CancellationToken;
        string manifest = Path.Combine(QualityDirectory, "corpus.json");
        var corpus = await EvaluationFiles.LoadAsync(manifest, token);
        Assert.True(corpus.Documents.Length >= 6);
        Assert.True(corpus.Queries.Length >= 60);
        foreach (string category in RequiredClasses)
        {
            Assert.True(corpus.Queries.Count(query => query.Class == category) >= 5, category);
        }
        Assert.All(corpus.Queries, query => Assert.Equal(query.Class == "no-answer", query.Judgments.Length == 0));
        await VerifyTextAnchorsAsync(corpus, token);

        var report = await CorpusEvaluation.EvaluateAsync(manifest, FontPath, null, token);
        var textDocuments = corpus.Documents.Where(doc => doc.Format == FileFormat.Pdf && Path.GetExtension(doc.Source) == ".txt")
            .Select(doc => doc.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var doc in report.Documents)
        {
            output.WriteLine($"{doc.Id}: {doc.PageCount} pages, {doc.FragmentCount} fragments, {doc.SectionsWithMultipleFragments} sections with ≥ 2 fragments, SHA-256 {doc.PdfSha256}");
            if (doc.Format == "pdf") Assert.True(doc.PageCount >= 3, doc.Id);
            else Assert.Null(doc.PageCount);
            if (textDocuments.Contains(doc.Id))
            {
                Assert.True(doc.FragmentCount >= 20, doc.Id);
                Assert.True(doc.SectionsWithMultipleFragments >= 3, doc.Id);
            }
        }

        foreach (string format in new[] { "docx", "txt", "md" })
        {
            var summary = report.Formats[format];
            Assert.True(summary.AnswerableQueries >= 3, format);
            Assert.True(summary.NoAnswerQueries >= 1, format);
            Assert.Equal(1, summary.NoAnswerRate);
            Assert.Equal(1, summary.Metrics.MrrAt10);
        }
        Assert.True(Assert.Single(report.Queries, query => query.Id == "t10-docx-toc").NoRelevantResults);
        var heading = Assert.Single(report.Queries, query => query.Id == "t10-docx-heading");
        Assert.Equal(1, heading.Measurement.DirectAnswerRank);
        Assert.Single(heading.RankedScores);

        var contrasts = report.Documents.SelectMany(doc => doc.SameSectionContrastQueries)
            .ToHashSet(StringComparer.Ordinal);
        Assert.True(contrasts.Count >= 8, $"Found {contrasts.Count} queries with separate, non-mergeable contrasts in one section.");
        foreach (string category in new[] { "natural-question", "negation", "different-meaning", "morph" })
        {
            Assert.Contains(corpus.Queries, query => query.Class == category && contrasts.Contains(query.Id));
        }
        var baseline = await EvaluationFiles.ReadAsync<EvaluationBaseline>(Path.Combine(QualityDirectory, "baseline.json"), token);
        WriteMetrics("overall", report.Overall);
        var overall = report.Overall.Metrics;
        WriteTarget("overall P@5norm", overall.PrecisionAt5Normalized.GetValueOrDefault(), 0.50);
        WriteTarget("overall R@10", overall.RecallAt10, 0.85);
        WriteTarget("overall MRR@10", overall.MrrAt10, 0.70);
        WriteTarget("overall nDCG@10", overall.NdcgAt10, 0.65);
        WriteTarget("no-answer", report.Overall.NoAnswerRate.GetValueOrDefault(), 0.80);
        foreach (var (category, summary) in report.Classes)
        {
            WriteMetrics(category, summary);
            if (category is "exact" or "morph" or "typo" or "synonym")
            {
                WriteTarget($"{category} R@10", summary.Metrics.RecallAt10, 0.95);
            }
        }
        foreach (var query in report.Queries.Where(query => query.ExpectedNoAnswer
                     ? !query.NoRelevantResults
                     : query.Measurement.DirectAnswerRank != 1 || query.Measurement.Metrics.RecallAt10 < 1))
        {
            output.WriteLine(FormattableString.Invariant(
                $"{query.Id}: direct answer rank {query.Measurement.DirectAnswerRank?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "absent"}, R@10 {query.Measurement.Metrics.RecallAt10:F3}, empty {query.NoRelevantResults}"));
        }

        Assert.NotNull(baseline.FirstRelevantRanks);
        Assert.Equal(report.ToBaseline().FirstRelevantRanks!.Keys, baseline.FirstRelevantRanks.Keys);
        Assert.Equal(baseline.Classes.Keys, report.Classes.Keys);
        foreach (var change in report.WorsenedRanks(baseline))
        {
            output.WriteLine($"{change.Id}: rank {change.PreviousRank} -> {change.CurrentRank?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "absent"}");
        }
        CheckRegression("overall", report.Overall, baseline.Overall);
        foreach (var (category, summary) in report.Classes)
        {
            CheckRegression(category, summary, baseline.Classes[category]);
        }
    }

    [Fact]
    [Trait("AC", "AC-02")]
    [Trait("AC", "AC-31")]
    [Trait("Category", "Slow")]
    public async Task RunAsync_QualityWorkload_FindsLatePageAndMeetsIndexAndSearchBudgets()
    {
        var queries = PdfBenchmark.DefaultQueries();
        Assert.Equal(50, queries.Distinct(StringComparer.Ordinal).Count());
        var result = await PdfBenchmark.RunAsync(Path.Combine(QualityDirectory, "docs", "coastal-station.json"),
            queries, FontPath, null, TestContext.Current.CancellationToken);

        output.WriteLine(FormattableString.Invariant(
            $"{result.PageCount} pages, {result.FragmentCount} fragments, {result.AnsweredQueries}/{result.QueryCount} answered, marker pp. {result.MarkerPageStart}–{result.MarkerPageEnd}"));
        output.WriteLine(FormattableString.Invariant(
            $"Extraction {result.ExtractionMs:F2} ms, indexing {result.IndexingMs:F2} ms, total {result.TotalBuildMs:F2} ms, peak {result.PeakWorkingSetBytes / 1048576d:F2} MiB, index/text {result.IndexToTextRatio:F3}"));
        output.WriteLine(FormattableString.Invariant(
            $"Warm Smart search p50 {result.SearchP50Ms:F2} ms, p95 {result.SearchP95Ms:F2} ms, max {result.SearchMaxMs:F2} ms"));

        Assert.True(result.PageCount >= 1500);
        // The exact phrase can be inside a two-page fragment once running margins are removed.
        int markerStart = Assert.IsType<int>(result.MarkerPageStart);
        int markerEnd = Assert.IsType<int>(result.MarkerPageEnd);
        Assert.InRange(markerStart, 1426, 1427);
        Assert.InRange(markerEnd, 1427, markerStart + 1);
        Assert.InRange(result.TotalBuildMs, 0, TimeSpan.FromMinutes(3).TotalMilliseconds);
        Assert.InRange(result.PeakWorkingSetBytes, 1, 1L << 30);
        Assert.Equal(50, result.QueryCount);
        Assert.Equal(50, result.AnsweredQueries);
        Assert.InRange(result.IndexToTextRatio, double.Epsilon, 3);
        Assert.InRange(result.SearchP95Ms, 0, 500);
    }

    [Fact]
    [Trait("AC", "AC-17")]
    public void Score_RepeatedAnchorAndGradeZeroHit_CreditsEachAnchorOnce()
    {
        var result = AnchorScoring.Score([
            new("report", "gamma"),
            new("report", "alpha\nbeta"),
            new("report", "alpha beta"),
            new("report", "delta")
        ], [
            new("report", "alpha beta", 3),
            new("report", "gamma", 0),
            new("report", "delta", 1)
        ]);

        Assert.Equal(2, result.FirstRelevantRank);
        Assert.Equal(2, result.DirectAnswerRank);
        Assert.Equal(0.4, result.Metrics.PrecisionAt5);
        Assert.Equal(0.4, result.PrecisionAt5Ceiling);
        Assert.True(result.SuccessAt5);
        Assert.True(result.DistractorAboveRelevant);
        Assert.Equal(1.0, result.Metrics.RecallAt10);
        Assert.Equal(0.5, result.Metrics.MrrAt10);
        Assert.Equal((7 / Math.Log2(3) + 1 / Math.Log2(5)) / (7 + 1 / Math.Log2(3)),
            result.Metrics.NdcgAt10, precision: 12);
    }

    [Fact]
    [Trait("AC", "AC-17")]
    public void Score_DistractorFoundWithoutEligibleAnswer_CountsOnlyWithinTopTwenty()
    {
        Judgment[] judgments = [new("report", "direct answer", 3), new("report", "wrong interpretation", 0)];
        RankedExcerpt distractor = new("report", "wrong interpretation");
        var earlierHits = Enumerable.Repeat(new RankedExcerpt("report", "unjudged passage"), 19).ToArray();

        var result = AnchorScoring.Score([.. earlierHits, distractor], judgments);

        Assert.Null(result.FirstRelevantRank);
        Assert.True(result.DistractorAboveRelevant);
        Assert.False(AnchorScoring.Score([.. earlierHits, earlierHits[0], distractor], judgments).DistractorAboveRelevant);
    }

    [Fact]
    [Trait("AC", "AC-17")]
    public async Task GenerateFromSourceAsync_ColumnCorpus_FlowsAcrossColumnsAndWrapsJudgedAnchors()
    {
        var token = TestContext.Current.CancellationToken;
        var corpus = await EvaluationFiles.LoadAsync(Path.Combine(QualityDirectory, "corpus.json"), token);
        var source = Assert.Single(corpus.Documents, doc => doc.Layout == CorpusLayout.Columns);
        var anchors = corpus.Queries.Where(query => query.Doc == source.Id).SelectMany(query => query.Judgments)
            .Select(judgment => AnchorScoring.NormalizeAnchor(judgment.Anchor)).ToHashSet(StringComparer.Ordinal);
        var directory = Directory.CreateTempSubdirectory("sfs-quality-columns-");
        try
        {
            string path = Path.Combine(directory.FullName, "columns.pdf");
            await EvaluationPdf.GenerateFromSourceAsync(Path.Combine(QualityDirectory, source.Source), source.Layout,
                path, FontPath, token);

            using var pdf = PdfDocument.Open(path);
            var wrapped = new HashSet<string>(StringComparer.Ordinal);
            int flowingPages = 0;
            foreach (var page in pdf.GetPages())
            {
                var bodyWords = page.GetWords().Where(word => word.BoundingBox.Top < 740).ToArray();
                // Content-stream order is the order the generator laid down the words.
                var bodyLetters = page.Letters.Where(letter => letter.BoundingBox.Top < 740).ToArray();
                if (bodyLetters.Any(letter => letter.StartBaseLine.X >= 300))
                {
                    flowingPages++;
                    Assert.Equal(bodyLetters.OrderBy(letter => letter.StartBaseLine.X >= 300), bodyLetters);
                }
                var lines = bodyWords.GroupBy(word => (Right: word.BoundingBox.Left >= 300,
                        Baseline: word.Letters[0].StartBaseLine.Y))
                    .OrderBy(group => group.Key.Right).ThenByDescending(group => group.Key.Baseline)
                    .Select(group => string.Join(' ', group.OrderBy(word => word.BoundingBox.Left).Select(word => word.Text)))
                    .ToArray();
                string flow = string.Join(' ', lines);
                foreach (string anchor in anchors)
                {
                    if (flow.Contains(anchor, StringComparison.Ordinal) &&
                        !lines.Any(line => line.Contains(anchor, StringComparison.Ordinal)))
                    {
                        wrapped.Add(anchor);
                    }
                }
            }

            Assert.True(flowingPages > 0, "The body must continue into the right column.");
            Assert.True(wrapped.Count >= 3, $"Found {wrapped.Count} wrapped judgment anchors.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private async Task VerifyTextAnchorsAsync(EvaluationFiles corpus, CancellationToken cancellationToken)
    {
        foreach (var document in corpus.Documents.Where(doc => doc.Format == FileFormat.Pdf && Path.GetExtension(doc.Source) == ".txt"))
        {
            string source = await File.ReadAllTextAsync(Path.Combine(corpus.Directory, document.Source), cancellationToken);
            if (document.Layout == CorpusLayout.Tables)
            {
                source = source.Replace("|", " | ", StringComparison.Ordinal);
            }
            var sections = source.Split("# ", StringSplitOptions.RemoveEmptyEntries);
            string[][] words = [.. sections.Select(section => Regex.Matches(section[(section.IndexOf('\n') + 1)..],
                    @"[\p{L}\p{N}][\p{L}\p{N}-]*")
                .Select(match => match.Value.ToLowerInvariant()).ToArray())];
            var sharedRatio = SharedTextRatio(words);
            output.WriteLine(FormattableString.Invariant($"{document.Id}: {sharedRatio:P2} shared words, by eight-word shingles"));
            Assert.InRange(sharedRatio, 0, 0.15);
            for (int i = 0; i < words.Length; i++)
            {
                Assert.True(words[i].Length is >= 700 and <= 1500,
                    $"{document.Id}: {sections[i].Split('\n')[0]} has {words[i].Length} words.");
            }
            foreach (var judgment in corpus.Queries.SelectMany(query => query.Judgments).Where(item => item.Doc == document.Id))
            {
                int first = source.IndexOf(judgment.Anchor, StringComparison.Ordinal);
                Assert.True(first >= 0 && first == source.LastIndexOf(judgment.Anchor, StringComparison.Ordinal),
                    $"Anchor must occur once in {document.Id}: {judgment.Anchor}");
            }
        }
    }

    private static double SharedTextRatio(string[][] sections)
    {
        const int shingleSize = 8;
        var sectionByShingle = new Dictionary<string, int>(StringComparer.Ordinal);
        var shingles = new string[sections.Length][];
        for (int section = 0; section < sections.Length; section++)
        {
            var words = sections[section];
            shingles[section] = new string[Math.Max(0, words.Length - shingleSize + 1)];
            for (int start = 0; start < shingles[section].Length; start++)
            {
                string shingle = string.Join(' ', words, start, shingleSize);
                shingles[section][start] = shingle;
                if (!sectionByShingle.TryAdd(shingle, section) && sectionByShingle[shingle] != section)
                {
                    sectionByShingle[shingle] = -1;
                }
            }
        }

        int sharedWords = 0;
        for (int section = 0; section < sections.Length; section++)
        {
            int coveredThrough = 0;
            for (int start = 0; start < shingles[section].Length; start++)
            {
                if (sectionByShingle[shingles[section][start]] == -1)
                {
                    int end = start + shingleSize;
                    sharedWords += end - Math.Max(start, coveredThrough);
                    coveredThrough = end;
                }
            }
        }

        return sharedWords / (double)sections.Sum(section => section.Length);
    }

    private void WriteMetrics(string name, MeasurementSummary summary)
    {
        var m = summary.Metrics;
        string empty = summary.NoAnswerRate?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "—";
        string ceiling = summary.PrecisionAt5Ceiling?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "—";
        string success = summary.SuccessAt5?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "—";
        output.WriteLine(FormattableString.Invariant(
            $"{name} ({summary.AnswerableQueries} rated, {summary.NoAnswerQueries} empty): P@5 {m.PrecisionAt5:F3}, P@5norm {m.PrecisionAt5Normalized:F3}, R@10 {m.RecallAt10:F3}, MRR@10 {m.MrrAt10:F3}, nDCG@10 {m.NdcgAt10:F3}, no-answer {empty}, P@5 ceiling {ceiling}, Success@5 {success}, grade-0 above {summary.DistractorsAboveRelevant}"));
    }

    private void WriteTarget(string metric, double current, double target)
    {
        output.WriteLine(FormattableString.Invariant(
            $"{metric}: {current:F3}, target ≥ {target:F2} ({(current >= target ? "met" : "below target")})"));

        Assert.True(current >= target, FormattableString.Invariant($"{metric}: {current:F4} < {target:F4}"));
    }

    private static void CheckRegression(string category, MeasurementSummary current, MeasurementSummary baseline)
    {
        Assert.Equal(baseline.AnswerableQueries, current.AnswerableQueries);
        Assert.Equal(baseline.NoAnswerQueries, current.NoAnswerQueries);
        var delta = current.Metrics.Subtract(baseline.Metrics);
        // Baselines written before P@5norm was introduced have no comparable value.
        if (baseline.Metrics.PrecisionAt5Normalized.HasValue)
        {
            Assert.NotNull(delta.PrecisionAt5Normalized);
            Check("P@5norm", delta.PrecisionAt5Normalized.Value);
        }
        Check("R@10", delta.RecallAt10);
        Check("MRR@10", delta.MrrAt10);
        Check("nDCG@10", delta.NdcgAt10);
        if (baseline.NoAnswerRate is double rate)
        {
            Assert.NotNull(current.NoAnswerRate);
            Check("no-answer", current.NoAnswerRate.Value - rate);
        }

        void Check(string metric, double value) =>
            Assert.True(value >= -0.02 - 1e-12, FormattableString.Invariant($"{category} {metric} delta {value:F4}"));
    }
}
