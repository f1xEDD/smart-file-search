using System.Globalization;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using SmartFileSearch.Application.Evaluation;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using Xunit;

namespace SmartFileSearch.IntegrationTests.Indexing;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NativeFormatBenchmarkDefinition
{
    public const string Name = "Native format indexing performance";
}

[Collection(NativeFormatBenchmarkDefinition.Name)]
[Trait("Category", "Slow")]
public sealed class NativeFormatPerformanceTests(ITestOutputHelper output)
{
    private const string Marker = "vermilion sextant";
    private const long MiB = 1024 * 1024;
    private const string SeedText = "calibration longitudinal horizontal spectrometer reservoir instrumentation " +
        "thermoplastic thermodynamic electrolytic crystalline interference condensation polarimetry ";
    private static readonly string Font = Path.Combine(AppContext.BaseDirectory, "fixtures", "fonts", "DejaVuSans.ttf");

    [Fact]
    [Trait("AC", "AC-01")]
    public Task IndexAsync_FiftyMiBOnOneTxtLine_KeepsManagedGrowthBounded() =>
        InWorkspaceAsync(async (directory, token) =>
        {
            string path = Path.Combine(directory, "long-line.txt");
            await WriteTextAsync(path, 50 * MiB, "", "", token);
            await LocalSearchLibrary.PreloadDictionariesAsync().WaitAsync(token);
            var managed = new ManagedHeapSamples(IndexingStage.Extracting, 25 * MiB, 50 * MiB);
            var result = await MeasureAsync(path, managed, token);
            Assert.InRange(result.PeakWorkingSetBytes, 1, 1L << 30);
            AssertHeap(managed);
        });

    [Fact]
    [Trait("AC", "AC-01")]
    public Task IndexAsync_TwentyThousandDocxParagraphsWithTables_MeetsProportionalBudget() =>
        InWorkspaceAsync(async (directory, token) =>
        {
            const int paragraphs = 20_000;
            const int wordsPerParagraph = 27;
            string path = Path.Combine(directory, "work-order.docx");
            WriteDocx(path, paragraphs, token);
            await LocalSearchLibrary.PreloadDictionariesAsync().WaitAsync(token);
            var managed = new ManagedHeapSamples(IndexingStage.Fragmenting, paragraphs / 2, paragraphs);
            var result = await MeasureAsync(path, managed, token);
            double limitMs = TimeSpan.FromMinutes(3).TotalMilliseconds * (paragraphs * wordsPerParagraph / 750_000d);
            Assert.InRange(result.TotalBuildMs, 0, limitMs);
            Assert.InRange(result.PeakWorkingSetBytes, 1, 1L << 30);
            AssertHeap(managed);
        });

    [Fact]
    [Trait("AC", "AC-01")]
    public Task IndexAsync_TwentyMiBMarkdown_IndexesMarkerAndMeasuresMemory() =>
        InWorkspaceAsync(async (directory, token) =>
        {
            string path = Path.Combine(directory, "large.md");
            await WriteTextAsync(path, 20 * MiB, "# Spectrometer\n\n", "\n\n", token);
            await LocalSearchLibrary.PreloadDictionariesAsync().WaitAsync(token);
            await MeasureAsync(path, null, token);
        });

    private async Task<BenchmarkReport> MeasureAsync(string path, IProgress<IndexingProgress>? progress,
        CancellationToken cancellationToken)
    {
        var result = await PdfBenchmark.RunAsync(path, [Marker], Font, progress, cancellationToken);
        output.WriteLine(FormattableString.Invariant($"""
            {Path.GetExtension(path)} {new FileInfo(path).Length / (double)MiB:F2} MiB, {result.FragmentCount} fragments,
            extract {result.ExtractionMs:F1} ms, total {result.TotalBuildMs:F1} ms, peak RSS {result.PeakWorkingSetBytes / (double)MiB:F1} MiB,
            index/text {result.IndexToTextRatio:F3}, warm marker search {result.SearchP95Ms:F1} ms
            """));
        Assert.Equal(1, result.AnsweredQueries);
        Assert.Null(result.PageCount);
        Assert.InRange(result.IndexToTextRatio, double.Epsilon, 3);
        Assert.InRange(result.SearchP95Ms, 0, 500);
        return result;
    }

    private void AssertHeap(ManagedHeapSamples managed)
    {
        Assert.NotNull(managed.Middle);
        Assert.NotNull(managed.End);
        double midpoint = (managed.Middle.Value - managed.Baseline) / (double)MiB;
        double end = (managed.End.Value - managed.Baseline) / (double)MiB;
        output.WriteLine(FormattableString.Invariant($"Managed growth midpoint {midpoint:F2} MiB, end {end:F2} MiB"));
        Assert.True(Math.Max(midpoint, end) < 50);
        Assert.True(end - midpoint < 10);
    }

    private static async Task WriteTextAsync(string path, long size, string prefix, string separator,
        CancellationToken cancellationToken)
    {
        string paragraph = string.Concat(Enumerable.Repeat(SeedText, 12)).TrimEnd();
        string chunk = string.Concat(Enumerable.Repeat(paragraph + (separator.Length == 0 ? " " : separator), 28));
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteAsync(prefix.AsMemory(), cancellationToken);
        for (long count = prefix.Length; count < size; count += chunk.Length)
        {
            await writer.WriteAsync(chunk.AsMemory(), cancellationToken);
        }
        await writer.WriteAsync($"\n\n{Marker}\n".AsMemory(), cancellationToken);
    }

    private static void WriteDocx(string path, int paragraphs, CancellationToken cancellationToken)
    {
        using var package = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        using var writer = OpenXmlWriter.Create(package.AddMainDocumentPart());
        writer.WriteStartElement(new Document());
        writer.WriteStartElement(new Body());
        var random = new Random(714);
        for (int i = 0; i < paragraphs; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string code = random.NextInt64().ToString("X", CultureInfo.InvariantCulture);
            writer.WriteElement(Paragraph($"{SeedText}{SeedText}{code}"));
            if (i % 100 == 0)
            {
                writer.WriteElement(new Table(new TableRow(new TableCell(Paragraph("Batch record")),
                    new TableCell(Paragraph(code)))));
            }
        }
        writer.WriteElement(Paragraph(Marker));
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static Paragraph Paragraph(string text) => new(new Run(new Text(text)));

    private static async Task InWorkspaceAsync(Func<string, CancellationToken, Task> action)
    {
        var workspace = Directory.CreateTempSubdirectory("sfs-native-benchmark-");
        try { await action(workspace.FullName, TestContext.Current.CancellationToken); }
        finally { workspace.Delete(recursive: true); }
    }

    private sealed class ManagedHeapSamples(IndexingStage stage, long midpoint, long end) : IProgress<IndexingProgress>
    {
        public long Baseline { get; } = GC.GetTotalMemory(forceFullCollection: true);
        public long? Middle { get; private set; }
        public long? End { get; private set; }

        public void Report(IndexingProgress value)
        {
            if (value.Stage != stage) return;
            if (value.ProcessedUnits >= midpoint) Middle ??= GC.GetTotalMemory(forceFullCollection: true);
            if (value.ProcessedUnits >= end) End ??= GC.GetTotalMemory(forceFullCollection: true);
        }
    }
}
