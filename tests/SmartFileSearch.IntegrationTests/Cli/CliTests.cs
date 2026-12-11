using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SmartFileSearch.Cli;
using SmartFileSearch.TestFixtures;
using UglyToad.PdfPig.Content;
using Xunit;

namespace SmartFileSearch.IntegrationTests.Cli;

public sealed class CliTests(CliBuild cli) : IClassFixture<CliBuild>
{
    [Theory]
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
        string text = Path.Combine(storage.Path, "source.txt");
        string corrupt = Path.Combine(storage.Path, "corrupt.pdf");
        await File.WriteAllTextAsync(text, "This file uses an extractor planned for Phase 2.", token);
        await File.WriteAllTextAsync(corrupt, "%PDF-1.7\nThis file has a broken PDF structure.", token);
        using var scanned = new PdfFixture();
        scanned.Write(builder => PdfFixture.AddScanPage(builder));

        foreach (var (path, errorCode) in new[]
                 {
                     (text, "UnsupportedFormat"), (corrupt, "CorruptedDocument"), (scanned.Path, "NoTextLayer"),
                     (cli.FixturePath("password-protected.pdf"), "PasswordProtected")
                 })
        {
            var result = await cli.RunAsync(["index", path, "--data-dir", storage.Path], token);
            Assert.Equal(2, result.ExitCode);
            Assert.Empty(result.Output);
            Assert.Contains(errorCode, result.Error, StringComparison.Ordinal);
        }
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

        var retry = await cli.RunAsync(arguments, token);
        Assert.True(retry.ExitCode == 0, retry.Error);
        Assert.Contains("\tindexed\t", retry.Output, StringComparison.Ordinal);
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
        Assert.NotEmpty(invalid.Error);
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
    public async Task RunAsync_StoragePathThrowsArgumentException_ReturnsTwo()
    {
        var token = TestContext.Current.CancellationToken;
        using var output = new StringWriter();
        using var error = new StringWriter();

        // Invoke directly so the embedded null reaches StoragePaths instead of the process argument transport.
        int exitCode = await SfsCli.RunAsync(["list", "--data-dir", "bad\0directory", "--verbose"], output, error, token);

        Assert.Equal(2, exitCode);
        Assert.Empty(output.ToString());
        Assert.Contains("System.ArgumentException", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("StoragePaths", error.ToString(), StringComparison.Ordinal);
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
