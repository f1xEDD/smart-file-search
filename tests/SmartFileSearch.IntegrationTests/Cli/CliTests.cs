using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application;
using SmartFileSearch.Cli;
using SmartFileSearch.Core.History;
using SmartFileSearch.Core.Search;
using SmartFileSearch.TestFixtures;
using Xunit;
using PageSize = UglyToad.PdfPig.Content.PageSize;

namespace SmartFileSearch.IntegrationTests.Cli;

public sealed class CliTests(CliBuild cli) : IClassFixture<CliBuild>
{
    [Theory]
    [InlineData("search", "file.pdf", "text", "--exact", "--semantic-only")]
    [InlineData("unknown-command")]
    [InlineData("index", "missing.pdf")]
    [InlineData("search", "file.pdf", "text", "--top", "0")]
    [InlineData("search", "file.pdf", "text", "--sensitivity", "invalid")]
    public async Task RunAsync_InvalidInput_ReturnsOneAndWritesError(params string[] arguments)
    {
        var result = await cli.RunAsync(arguments, TestContext.Current.CancellationToken);
        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.NotEmpty(result.Error);
    }

    [Fact]
    public async Task RunAsync_UnsupportedCorruptAndImageOnlyDocuments_ReturnsTwo()
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        string text = Path.Combine(storage.Path, "legacy.doc");
        string brokenDocx = Path.Combine(storage.Path, "broken.docx");
        string encryptedDocx = Path.Combine(storage.Path, "encrypted.docx");
        string corrupt = Path.Combine(storage.Path, "corrupt.pdf");
        await File.WriteAllBytesAsync(text, [0xD0, 0xCF, 0x11, 0xE0], token);
        await File.WriteAllBytesAsync(encryptedDocx, [0xD0, 0xCF, 0x11, 0xE0], token);
        await File.WriteAllBytesAsync(brokenDocx, "PK\x03\x04 truncated"u8.ToArray(), token);
        await File.WriteAllTextAsync(corrupt, "%PDF-1.7\nThis file has a broken PDF structure.", token);
        using var scanned = new PdfFixture();
        scanned.Write(builder => PdfFixture.AddScanPage(builder));

        foreach (var (path, errorCode) in new[]
                 {
                     (text, "UnsupportedFormat"), (corrupt, "CorruptedDocument"), (scanned.Path, "NoTextLayer"),
                     (brokenDocx, "CorruptedDocument"), (encryptedDocx, "PasswordProtected"),
                     (cli.FixturePath("password-protected.pdf"), "PasswordProtected")
                 })
        {
            var result = await cli.RunAsync(["index", path, "--data-dir", storage.Path], token);
            Assert.Equal(2, result.ExitCode);
            Assert.Empty(result.Output);
            Assert.Contains(errorCode, result.Error, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("index")]
    [InlineData("search", "calibration")]
    public async Task RunAsync_MissingSource_ReturnsOneWithPath(string command, string? query = null)
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        string missing = Path.Combine(storage.Path, "missing.pdf");
        string[] args = query is null ? [command, missing] : [command, missing, query];

        var result = await cli.RunAsync([.. args, "--data-dir", storage.Path], token);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains(missing, result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en", "The source file is missing, locked, or unreadable")]
    [InlineData("ru", "Исходный файл отсутствует, заблокирован или недоступен для чтения")]
    public async Task RunAsync_ExclusiveSourceLock_ReturnsTwoWithLocalizedMessage(string language, string message)
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        string source = Path.Combine(storage.Path, "calibration.txt");
        await File.WriteAllTextAsync(source, "Synthetic calibration guide.", token);
        using var locked = File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using var probe = File.OpenRead(source);
            Assert.Skip("The filesystem allows reading through FileShare.None.");
        }
        catch (IOException)
        {
            // The actively held file triggers the real source-open failure.
        }

        string expected = $"{message}: '{source}'.";
        await VerifyLocalizedErrorAsync(["index", source], storage, language, "SourceUnavailable", expected);
        await VerifyLocalizedErrorAsync(["search", source, "calibration"], storage, language, "SourceUnavailable", expected);
    }

    [Theory]
    [InlineData("en", "Could not write or publish the index in local storage.")]
    [InlineData("ru", "Не удалось записать или опубликовать индекс в локальном хранилище.")]
    public async Task RunAsync_BlockedIndexStorage_ReturnsTwoWithLocalizedMessage(string language, string message)
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        string source = Path.Combine(storage.Path, "calibration.txt");
        await File.WriteAllTextAsync(source, "Synthetic calibration guide.", token);
        string indexes = Path.Combine(storage.Path, "indexes");
        await File.WriteAllTextAsync(indexes, "Synthetic file blocks creation of the index directory.", token);

        await VerifyLocalizedErrorAsync(["index", source], storage, language, "IndexStorageFailed", message);
    }

    private static async Task VerifyLocalizedErrorAsync(string[] args, TempLibrary storage,
        string language, string code, string message)
    {
        var culture = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(language);
        try
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            int exitCode = await SfsCli.RunAsync([.. args, "--data-dir", storage.Path], output, error,
                TestContext.Current.CancellationToken);
            Assert.Equal(2, exitCode);
            Assert.Empty(output.ToString());
            Assert.EndsWith($"{code}: {message}", error.ToString().TrimEnd(), StringComparison.Ordinal);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = culture;
        }
    }

    [Theory]
    [Trait("AC", "AC-01")]
    [Trait("AC", "AC-09")]
    [Trait("AC", "AC-10")]
    [InlineData("docx", ".docx")]
    [InlineData("docx", ".txt")]
    [InlineData("txt", ".txt")]
    [InlineData("md", ".md")]
    public async Task RunAsync_NativeDocument_IndexAndSearchReturnRankOneWithFormatLocation(string format, string extension)
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        string source = Path.Combine(storage.Path, $"document{extension}");
        const string phrase = "cerulean prism calibration";
        string canonical;
        if (format == "docx")
        {
            using var package = WordprocessingDocument.Create(source, WordprocessingDocumentType.Document);
            package.AddMainDocumentPart().Document = new Document(new Body(
                new Paragraph(new ParagraphProperties(new OutlineLevel { Val = 0 }), new Run(new Text("Optics"))),
                new Paragraph(new Run(new Text(phrase)))));
            canonical = $"Optics\n{phrase}";
        }
        else if (format == "txt")
        {
            await File.WriteAllTextAsync(source, $"\r\n{phrase}\r\nSecond line.", new UTF32Encoding(true, true), token);
            canonical = $"{phrase}\nSecond line.";
        }
        else
        {
            await File.WriteAllTextAsync(source, $"---\nlabel: metadata\n---\n\n**{phrase}**\nSecond line.", token);
            canonical = $"{phrase}\nSecond line.";
        }

        var indexed = await cli.RunAsync(["index", source, "--data-dir", storage.Path], token);
        Assert.True(indexed.ExitCode == 0, indexed.Error);
        Assert.Contains("\tindexed\t", indexed.Output, StringComparison.Ordinal);
        if (format == "txt") Assert.Contains("Encoding: utf-32BE", indexed.Error, StringComparison.OrdinalIgnoreCase);

        string[] args = ["search", source, $"\"{phrase}\"", "--exact", "--top", "1", "--data-dir", storage.Path];
        var result = await cli.RunAsync([.. args, "--json"], token);
        Assert.True(result.ExitCode == 0, result.Error);
        using var json = JsonDocument.Parse(result.Output);
        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        var hit = Assert.Single(root.GetProperty("results").EnumerateArray());
        string text = hit.GetProperty("text").GetString()!;
        Assert.Contains(phrase, text, StringComparison.Ordinal);
        Assert.Equal(text, canonical[hit.GetProperty("charStart").GetInt32()..hit.GetProperty("charEnd").GetInt32()]);
        Assert.False(hit.TryGetProperty("pageStart", out _));
        Assert.False(hit.TryGetProperty("pageEnd", out _));

        int firstLine = format == "txt" ? 2 : 5;
        if (format == "docx")
        {
            Assert.Equal(0, hit.GetProperty("paragraphIndex").GetInt32());
            Assert.Equal("Optics", Assert.Single(hit.GetProperty("sectionPath").EnumerateArray()).GetString());
            Assert.False(hit.TryGetProperty("lineStart", out _));
        }
        else
        {
            Assert.Equal(firstLine, hit.GetProperty("lineStart").GetInt32());
            Assert.Equal(firstLine + 1, hit.GetProperty("lineEnd").GetInt32());
            Assert.False(hit.TryGetProperty("paragraphIndex", out _));
        }

        foreach (string lang in new[] { "ru", "en" })
        {
            var human = await cli.RunAsync([.. args, "--lang", lang], token);
            Assert.True(human.ExitCode == 0, human.Error);
            string location = format == "docx"
                ? lang == "ru" ? "абзац 1" : "paragraph 1"
                : $"{(lang == "ru" ? "строки" : "lines")} {firstLine}–{firstLine + 1}";
            Assert.Contains(location, human.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RunAsync_MultiMegabyteTxt_PrintsBoundedProgressAndCompletesExtraction()
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        string path = Path.Combine(storage.Path, "synthetic.log.txt");
        string chunk = string.Concat(Enumerable.Repeat("copper spectrometer measurement recorded ", 1500));
        await using (var writer = new StreamWriter(path))
        {
            for (int i = 0; i < 96; i++) await writer.WriteAsync(chunk.AsMemory(), token);
        }

        var result = await cli.RunAsync(["index", path, "--data-dir", storage.Path], token);

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.InRange(result.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length, 2, 104);
        long bytes = new FileInfo(path).Length;
        Assert.Contains($"Extracting: {bytes}/{bytes}", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_SearchByPathThenId_EmitsVersionedJsonAndIsolatesDataDirectories()
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        using var other = new TempLibrary();
        using var pdf = CreatePdf();
        var initial = await cli.RunAsync(
            ["--data-dir", storage.Path, "search", pdf.Path, "hydraulic manifold", "--top", "1", "--json", "--explain", "--lang", "ru"], token);
        Assert.True(initial.ExitCode == 0, initial.Error);
        Assert.Contains("Extracting", initial.Error, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(initial.Output);
        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        var id = root.GetProperty("documentId").GetGuid();
        Assert.False(root.GetProperty("noRelevantResults").GetBoolean());
        Assert.Equal(JsonValueKind.Array, root.GetProperty("notices").ValueKind);
        var hit = Assert.Single(root.GetProperty("results").EnumerateArray());
        string excerpt = hit.GetProperty("text").GetString()!;
        Assert.Contains("hydraulic manifold", excerpt, StringComparison.Ordinal);
        Assert.Equal(1, hit.GetProperty("pageStart").GetInt32());
        Assert.Equal(1, hit.GetProperty("pageEnd").GetInt32());
        Assert.True(hit.GetProperty("charEnd").GetInt64() > hit.GetProperty("charStart").GetInt64());
        Assert.True(hit.GetProperty("score").GetDouble() > 0);
        Assert.NotEmpty(hit.GetProperty("relevanceTier").GetString()!);
        Assert.NotEmpty(hit.GetProperty("fragmentIds").EnumerateArray());
        Assert.NotEmpty(hit.GetProperty("highlights").EnumerateArray());
        Assert.Equal(JsonValueKind.Array, hit.GetProperty("sectionPath").ValueKind);
        var range = hit.GetProperty("snippetRange");
        Assert.Equal(excerpt[range.GetProperty("start").GetInt32()..range.GetProperty("end").GetInt32()],
            hit.GetProperty("snippet").GetString());
        Assert.Equal(1, hit.GetProperty("lexicalRank").GetInt32());
        Assert.Contains("покрытие", hit.GetProperty("explanation").GetString(), StringComparison.Ordinal);

        var reuse = await cli.RunAsync(["index", pdf.Path, "--data-dir", storage.Path], token);
        Assert.Equal(0, reuse.ExitCode);
        Assert.StartsWith($"{id:D}\treused\t", reuse.Output, StringComparison.Ordinal);
        var force = await cli.RunAsync(["index", pdf.Path, "--force", "--data-dir", storage.Path], token);
        Assert.Equal(0, force.ExitCode);
        Assert.StartsWith($"{id:D}\tindexed\t", force.Output, StringComparison.Ordinal);

        var byId = await cli.RunAsync(
            ["search", id.ToString("D"), "\"hydraulic manifold\"", "--exact", "--explain", "--lang", "en", "--data-dir", storage.Path], token);
        Assert.True(byId.ExitCode == 0, byId.Error);
        Assert.Empty(byId.Error);
        Assert.Contains("coverage", byId.Output, StringComparison.Ordinal);
        Assert.Contains($"{id:D}\tReady\t", (await cli.RunAsync(["list", "--data-dir", storage.Path], token)).Output,
            StringComparison.Ordinal);
        var isolated = await cli.RunAsync(["list", "--data-dir", other.Path], token);
        Assert.Equal(0, isolated.ExitCode);
        Assert.Empty(isolated.Output);

        Assert.Equal(0, (await cli.RunAsync(["delete", id.ToString("D"), "--data-dir", storage.Path], token)).ExitCode);
        var deleted = await cli.RunAsync(["search", id.ToString("D"), "manifold", "--data-dir", storage.Path], token);
        Assert.Equal(1, deleted.ExitCode);
        Assert.Contains("Unknown document ID", deleted.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 3)]
    public async Task RunAsync_EmptySearch_ReturnsThreeOnlyWhenRequested(bool failOnEmpty, int exitCode)
    {
        using var storage = new TempLibrary();
        using var pdf = CreatePdf();
        string[] arguments = ["search", pdf.Path, "planetary seismology", "--exact", "--json", "--data-dir", storage.Path];
        var result = await cli.RunAsync(failOnEmpty ? [.. arguments, "--fail-on-empty"] : arguments,
            TestContext.Current.CancellationToken);
        Assert.Equal(exitCode, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        Assert.True(json.RootElement.GetProperty("noRelevantResults").GetBoolean());
        Assert.Empty(json.RootElement.GetProperty("results").EnumerateArray());
    }

    [Fact]
    public async Task RunAsync_CancellationDuringExtraction_Returns130AndCanRetry()
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        using var pdf = CreatePdf();
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var error = new CancelOnExtractionWriter(cancelled);
        using var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        string[] arguments = ["index", pdf.Path, "--data-dir", storage.Path];
        Assert.Equal(130, await SfsCli.RunAsync(arguments, output, error, cancelled.Token));
        Assert.True(cancelled.IsCancellationRequested);
        Assert.Empty(output.ToString());
        Assert.Contains("Cancelled.", error.ToString(), StringComparison.Ordinal);
        string indexes = Path.Combine(storage.Path, "indexes");
        Assert.True(!Directory.Exists(indexes) || !Directory.EnumerateDirectories(indexes, "*.building").Any());
        var listed = await cli.RunAsync(["list", "--data-dir", storage.Path], token);
        Assert.Equal(0, listed.ExitCode);
        Assert.Contains("\tCancelled\t", listed.Output, StringComparison.Ordinal);

        var retry = await cli.RunAsync(arguments, token);
        Assert.True(retry.ExitCode == 0, retry.Error);
        Assert.Contains("\tindexed\t", retry.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_HistoryListsAndClearsInJsonAndCliSearchDoesNotWrite()
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        string source = Path.Combine(storage.Path, "sample.txt");
        await File.WriteAllTextAsync(source, "Synthetic harbor tide station.", token);
        using var services = new ServiceCollection().AddSmartFileSearch(new SmartFileSearchOptions(storage.Path))
            .BuildServiceProvider();
        var history = services.GetRequiredService<IQueryHistory>();
        var seed = new QueryHistoryItem("previous synthetic query", SearchMode.Exact, null, DateTimeOffset.UnixEpoch);
        await history.AddAsync(seed, token);

        var search = await cli.RunAsync(["search", source, "harbor tide", "--data-dir", storage.Path], token);
        Assert.True(search.ExitCode == 0, search.Error);
        Assert.Equal(seed, Assert.Single(await history.ListAsync(token)));

        var text = await cli.RunAsync(["history", "--data-dir", storage.Path], token);
        Assert.True(text.ExitCode == 0, text.Error);
        Assert.Contains(seed.Query, text.Output, StringComparison.Ordinal);
        var json = await cli.RunAsync(["history", "--json", "--data-dir", storage.Path], token);
        Assert.True(json.ExitCode == 0, json.Error);
        using var listed = JsonDocument.Parse(json.Output);
        Assert.Equal(1, listed.RootElement.GetProperty("schemaVersion").GetInt32());
        var entry = Assert.Single(listed.RootElement.GetProperty("entries").EnumerateArray());
        Assert.Equal(seed.Query, entry.GetProperty("query").GetString());
        Assert.Equal("exact", entry.GetProperty("mode").GetString());
        Assert.Equal(seed.TimestampUtc, entry.GetProperty("timestampUtc").GetDateTimeOffset());

        var clear = await cli.RunAsync(["history", "--clear", "--json", "--data-dir", storage.Path], token);
        Assert.True(clear.ExitCode == 0, clear.Error);
        using var cleared = JsonDocument.Parse(clear.Output);
        Assert.Empty(cleared.RootElement.GetProperty("entries").EnumerateArray());
        Assert.Empty(await history.ListAsync(token));
    }

    [Fact]
    [Trait("AC", "AC-17")]
    public async Task RunAsync_EvalWithBaseline_EmitsVersionedJsonMetricDeltasAndRankChanges()
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        string manifest = Path.Combine(storage.Path, "corpus.json");
        string baseline = Path.Combine(storage.Path, "baseline.json");
        await File.WriteAllTextAsync(manifest, """
            {"documents":[{"id":"guide","source":"guide.txt","language":"en","layout":"plain"}]}
            """, token);
        await File.WriteAllTextAsync(Path.Combine(storage.Path, "guide.txt"), "Inspect the hydraulic manifold weekly.", token);
        await File.WriteAllTextAsync(Path.Combine(storage.Path, "queries.json"), """
            [{"id":"sample","class":"exact","text":"alien geology","doc":"guide","mode":"exact","sensitivity":"medium",
            "judgments":[{"doc":"guide","anchor":"hydraulic manifold","grade":3}]}]
            """, token);
        await File.WriteAllTextAsync(baseline, """
            {"overall":{"answerableQueries":1,"noAnswerQueries":0,"metrics":
            {"precisionAt5":0.2,"recallAt10":1,"mrrAt10":1,"ndcgAt10":1,"precisionAt5Normalized":1}},
            "classes":{"exact":{"answerableQueries":1,"noAnswerQueries":0,"metrics":
            {"precisionAt5":0.2,"recallAt10":1,"mrrAt10":1,"ndcgAt10":1,"precisionAt5Normalized":1}}},
            "firstRelevantRanks":{"sample":1}}
            """, token);

        var result = await cli.RunAsync(["eval", manifest, "--baseline", baseline, "--json"], token);

        Assert.True(result.ExitCode == 0, result.Error);
        using var json = JsonDocument.Parse(result.Output);
        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        var report = root.GetProperty("report");
        Assert.Equal(0.2, report.GetProperty("overall").GetProperty("precisionAt5Ceiling").GetDouble());
        Assert.Equal(0, report.GetProperty("overall").GetProperty("metrics").GetProperty("precisionAt5Normalized").GetDouble());
        Assert.Equal("guide", Assert.Single(report.GetProperty("documents").EnumerateArray()).GetProperty("id").GetString());
        var deltas = root.GetProperty("deltas");
        Assert.Equal(-1, deltas.GetProperty("overall").GetProperty("metrics").GetProperty("precisionAt5Normalized").GetDouble());
        var classMetrics = deltas.GetProperty("classes").GetProperty("exact").GetProperty("metrics");
        Assert.Equal(-1, classMetrics.GetProperty("recallAt10").GetDouble());
        Assert.Equal(-1, classMetrics.GetProperty("precisionAt5Normalized").GetDouble());
        var worsened = Assert.Single(root.GetProperty("worsenedRanks").EnumerateArray());
        Assert.Equal("sample", worsened.GetProperty("id").GetString());
        Assert.Equal(1, worsened.GetProperty("previousRank").GetInt32());
        Assert.Equal(JsonValueKind.Null, worsened.GetProperty("currentRank").ValueKind);

        var text = await cli.RunAsync(["eval", manifest, "--baseline", baseline], token);
        Assert.True(text.ExitCode == 0, text.Error);
        Assert.Contains("Delta", text.Output, StringComparison.Ordinal);
        Assert.Contains("P@5norm", text.Output, StringComparison.Ordinal);
        Assert.Contains("sample\t1 -> absent in top 20", text.Output, StringComparison.Ordinal);

        await File.WriteAllTextAsync(manifest, "invalid JSON", token);
        var invalid = await cli.RunAsync(["eval", manifest, "--json"], token);
        Assert.Equal(1, invalid.ExitCode);
        Assert.Empty(invalid.Output);
        Assert.Contains("Invalid JSON", invalid.Error, StringComparison.Ordinal);
        Assert.Contains(manifest, invalid.Error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "AC-31")]
    public async Task RunAsync_BenchWithCustomQueries_EmitsVersionedJsonAndCountsAnswers()
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        using var pdf = CreatePdf();
        string queries = Path.Combine(storage.Path, "bench.txt");
        await File.WriteAllLinesAsync(queries, ["hydraulic manifold", "quasar redshift"], token);

        var result = await cli.RunAsync(["bench", pdf.Path, "--queries", queries, "--json"], token);
        Assert.True(result.ExitCode == 0, result.Error);
        using var json = JsonDocument.Parse(result.Output);
        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        var report = root.GetProperty("report");
        Assert.Equal(1, report.GetProperty("pageCount").GetInt32());
        Assert.Equal(2, report.GetProperty("queryCount").GetInt32());
        Assert.Equal(1, report.GetProperty("answeredQueries").GetInt32());
        Assert.Equal(report.GetProperty("searchMaxMs").GetDouble(), report.GetProperty("searchP95Ms").GetDouble());
        Assert.Equal(report.GetProperty("searchP50Ms").GetDouble(), report.GetProperty("searchP95Ms").GetDouble());
        Assert.True(report.GetProperty("peakWorkingSetBytes").GetInt64() > 0);
        Assert.Equal(JsonValueKind.Null, report.GetProperty("markerPageStart").ValueKind);

        var invalid = await cli.RunAsync(["bench", pdf.Path, "--generate"], token);
        Assert.Equal(1, invalid.ExitCode);
        Assert.Empty(invalid.Output);
        Assert.NotEmpty(invalid.Error);

        string corrupt = Path.Combine(storage.Path, "bad.pdf");
        await File.WriteAllTextAsync(corrupt, "%PDF-1.7\nBad structure.", token);
        var failed = await cli.RunAsync(["bench", corrupt, "--queries", queries], token);
        Assert.Equal(2, failed.ExitCode);
        Assert.Contains("CorruptedDocument", failed.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_UnexpectedStorageFailure_UsesExitTwoAndPrintsStackOnlyWhenVerbose()
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        string invalidDirectory = Path.Combine(storage.Path, "not-a-directory");
        await File.WriteAllTextAsync(invalidDirectory, "this is a file", token);

        var concise = await cli.RunAsync(["list", "--data-dir", invalidDirectory], token);
        var verbose = await cli.RunAsync(["list", "--data-dir", invalidDirectory, "--verbose"], token);

        Assert.Equal(2, concise.ExitCode);
        Assert.Equal(2, verbose.ExitCode);
        Assert.Empty(concise.Output);
        Assert.Empty(verbose.Output);
        Assert.NotEmpty(concise.Error);
        Assert.DoesNotContain("   at ", concise.Error, StringComparison.Ordinal);
        Assert.Contains(concise.Error.TrimEnd(), verbose.Error, StringComparison.Ordinal);
        Assert.Contains("   at ", verbose.Error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "AC-18")]
    public async Task RunAsync_HeadingOnlyResult_AddsConceptEvidenceWithoutChangingExplanationType()
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        string source = Path.Combine(storage.Path, "calibration.md");
        string[] paragraphs = [.. Enumerable.Range(1, 50).Select(number => FormattableString.Invariant(
            $"Record {number}: {string.Concat(Enumerable.Repeat("record measurements for the service technician. ", 20))}"))];
        await File.WriteAllTextAsync(source, $"# Spectrometer\n\n{string.Join("\n\n", paragraphs)}", token);

        var result = await cli.RunAsync(["search", source, "spectrometer", "--json", "--explain",
            "--data-dir", storage.Path], token);

        Assert.True(result.ExitCode == 0, result.Error);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        var hits = json.RootElement.GetProperty("results").EnumerateArray().ToArray();
        Assert.Contains(hits, hit => hit.GetProperty("explanation").ValueKind == JsonValueKind.String &&
            hit.GetProperty("highlights").GetArrayLength() == 0 &&
            hit.GetProperty("conceptMatches")[0].GetProperty("inHeading").GetBoolean());
    }

    [Theory]
    [Trait("AC", "AC-01")]
    [InlineData("ru", "Документ повреждён")]
    [InlineData("en", "The document is damaged")]
    public async Task RunAsync_MalformedDocxAndVerbose_RedactsSourceAndQueryFromDiagnostic(string language, string message)
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        string source = Path.Combine(storage.Path, "malformed.docx");
        using (var package = WordprocessingDocument.Create(source, WordprocessingDocumentType.Document))
        {
            package.AddMainDocumentPart().Document = new Document(new Body());
        }

        using (var zip = ZipFile.Open(source, ZipArchiveMode.Update))
        {
            zip.GetEntry("word/document.xml")!.Delete();
            using var part = new StreamWriter(zip.CreateEntry("word/document.xml").Open());
            part.Write("<syntheticPrivateDocumentMarker></misspelled>");
        }

        var result = await cli.RunAsync(["search", source, "syntheticPrivateQueryMarker", "--verbose",
            "--lang", language, "--data-dir", storage.Path], token);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains(message, result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("syntheticPrivate", result.Error, StringComparison.Ordinal);
        Assert.Contains("DocumentProcessingException", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_StoragePathThrowsArgumentException_ReturnsTwo()
    {
        var token = TestContext.Current.CancellationToken;
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Invoke directly so the embedded null reaches StoragePaths instead of the process argument transport.
        int exitCode = await SfsCli.RunAsync(["list", "--data-dir", "bad\0directory", "--verbose"], output, error, token);

        Assert.Equal(2, exitCode);
        Assert.Empty(output.ToString());
        string diagnostic = error.ToString();
        Assert.StartsWith("The storage directory path contains a null character.", diagnostic, StringComparison.Ordinal);
        Assert.Contains("System.ArgumentException", diagnostic, StringComparison.Ordinal);
        Assert.Contains("   at ", diagnostic, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("AC", "AC-12")]
    [InlineData("eval", 1)]
    [InlineData("list", 2)]
    public async Task RunAsync_UncInputOrDataDirectory_ReportsNetworkRestriction(string command, int expectedExit)
    {
        if (!OperatingSystem.IsWindows()) return;

        string unc = @"\\example.invalid\share\input.json";
        string[] args = command == "eval" ? [command, unc] : [command, "--data-dir", unc];
        var result = await cli.RunAsync(args, TestContext.Current.CancellationToken);

        Assert.Equal(expectedExit, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains("Network paths are unavailable", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "AC-12")]
    public async Task RunAsync_LinkedStorageEntry_ReportsWhichEntryWasRejected()
    {
        using var storage = new TempLibrary();
        using var target = new TempLibrary();
        string link = Path.Combine(storage.Path, "indexes");
        try
        {
            Directory.CreateSymbolicLink(link, target.Path);
        }
        catch (IOException exception) when (OperatingSystem.IsWindows() && (exception.HResult & 0xFFFF) == 1314)
        {
            Assert.Skip("Windows symbolic link creation requires Developer Mode or the create-link privilege.");
        }

        var result = await cli.RunAsync(["list", "--data-dir", storage.Path], TestContext.Current.CancellationToken);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains("The data directory entry is a symbolic link", result.Error, StringComparison.Ordinal);
        Assert.Contains(link, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_MissingEvaluationFile_ReportsPathAndReturnsOne()
    {
        using var storage = new TempLibrary();
        string path = Path.Combine(storage.Path, "missing.json");
        var result = await cli.RunAsync(["eval", path], TestContext.Current.CancellationToken);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains("Evaluation input file not found", result.Error, StringComparison.Ordinal);
        Assert.Contains(path, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_DuplicateEvaluationQueryIds_ReportsStructuralError()
    {
        using var storage = new TempLibrary();
        var token = TestContext.Current.CancellationToken;
        string manifest = Path.Combine(storage.Path, "corpus.json");
        await File.WriteAllTextAsync(manifest, """
            {"documents":[{"id":"guide","source":"guide.txt","language":"en","layout":"plain"}]}
            """, token);
        const string query = """
            {"id":"duplicate","class":"exact","text":"synthetic private query","doc":"guide","mode":"exact",
             "sensitivity":"medium","judgments":[]}
            """;
        await File.WriteAllTextAsync(Path.Combine(storage.Path, "queries.json"), $"[{query},{query}]", token);

        var result = await cli.RunAsync(["eval", manifest], token);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains("Duplicate query ID: 'duplicate'.", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic private query", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_MalformedEvaluationPdfRow_RedactsTheSourceTextEvenWhenVerbose()
    {
        using var storage = new TempLibrary();
        var token = TestContext.Current.CancellationToken;
        string manifest = Path.Combine(storage.Path, "corpus.json");
        await File.WriteAllTextAsync(manifest, """
            {"documents":[{"id":"guide","source":"guide.txt","language":"en","layout":"tables"}]}
            """, token);
        await File.WriteAllTextAsync(Path.Combine(storage.Path, "guide.txt"), "synthetic private PDF row", token);
        await File.WriteAllTextAsync(Path.Combine(storage.Path, "queries.json"), """
            [{"id":"sample","class":"exact","text":"synthetic private query","doc":"guide","mode":"exact",
              "sensitivity":"medium","judgments":[]}]
            """, token);

        var result = await cli.RunAsync(["eval", manifest, "--verbose"], token);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains("Expected 3 cells in a PDF source row.", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic private", result.Error, StringComparison.Ordinal);
    }

    private static PdfFixture CreatePdf()
    {
        var pdf = new PdfFixture();
        pdf.Write(builder => PdfFixture.AddLine(builder.AddPage(PageSize.A4), PdfFixture.LatinFont(builder),
            "Check the hydraulic manifold before opening the service panel.", 710));
        return pdf;
    }

    [Fact]
    public async Task RunAsync_CyrillicPdfName_RoundTripsThroughRedirectedOutput()
    {
        var token = TestContext.Current.CancellationToken;
        using var storage = new TempLibrary();
        using var pdf = CreatePdf();
        string path = Path.Combine(storage.Path, "Гидравлика.pdf");
        File.Copy(pdf.Path, path);

        var indexed = await cli.RunAsync(["index", path, "--data-dir", storage.Path], token);
        var listed = await cli.RunAsync(["list", "--data-dir", storage.Path], token);
        string missingPath = Path.Combine(storage.Path, "Отсутствует.pdf");
        var missing = await cli.RunAsync(["index", missingPath, "--data-dir", storage.Path], token);

        Assert.True(indexed.ExitCode == 0, indexed.Error);
        Assert.EndsWith("\t" + path, indexed.Output.TrimEnd(), StringComparison.Ordinal);
        Assert.True(listed.ExitCode == 0, listed.Error);
        Assert.EndsWith("\t" + path, listed.Output.TrimEnd(), StringComparison.Ordinal);
        Assert.Equal(1, missing.ExitCode);
        Assert.Contains(missingPath, missing.Error, StringComparison.Ordinal);
    }

    private sealed class TempLibrary : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sfs-cli-test-");
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }

    private sealed class CancelOnExtractionWriter(CancellationTokenSource cancellation)
        : StringWriter(System.Globalization.CultureInfo.InvariantCulture)
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value?.StartsWith("Extracting:", StringComparison.Ordinal) == true)
            {
                cancellation.Cancel();
            }
        }
    }
}

public sealed class CliBuild
{
    private readonly string _repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    private static string CliAssembly => typeof(SfsCli).Assembly.Location;

    internal Task<CliResult> RunAsync(string[] arguments, CancellationToken cancellationToken) =>
        RunDotnetAsync([CliAssembly, .. arguments], cancellationToken);

    internal string FixturePath(string file) => Path.Combine(_repository, "tests", "fixtures", "pdf", file);

    private async Task<CliResult> RunDotnetAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            WorkingDirectory = _repository
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start dotnet.");
        using var cleanup = cancellationToken.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // The process already exited.
            }
        });
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return new CliResult(process.ExitCode, await stdout, await stderr);
    }

    internal sealed record CliResult(int ExitCode, string Output, string Error);

}
