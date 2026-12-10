using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using AwesomeAssertions;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.DocumentProcessing.Fragmentation;
using SmartFileSearch.DocumentProcessing.Pdf;
using SmartFileSearch.TestFixtures;
using UglyToad.PdfPig.Content;
using Xunit;

namespace SmartFileSearch.IntegrationTests.Indexing;

public sealed class PdfIndexingTests(ITestOutputHelper output)
{
    [Fact]
    public async Task FindCandidatesAsync_ExtractedPdfWithInflection_FindsOriginalWordAndLemma()
    {
        var token = TestContext.Current.CancellationToken;
        using var pdf = new PdfFixture();
        pdf.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            var page = builder.AddPage(PageSize.A4);
            PdfFixture.AddLine(page, font, "The account statement records the completed payments for this month.", 760);
        });
        using var fixture = new IndexTestLibrary();
        var record = await fixture.Library.OpenAsync(pdf.Path, null, token);
        await using var extracted = await new PdfDocumentExtractor().ExtractAsync(pdf.Path, null, token);
        var fragments = new HierarchicalFragmenter().FragmentAsync(record.DocumentId, extracted.ReadBlocksAsync(token),
            new ChunkingOptions(), token);
        await fixture.PublishAsync(record with { Metadata = extracted.Metadata }, fragments, token);

        foreach (string word in new[] { "payments", "payment" })
        {
            var result = await fixture.Index.FindCandidatesAsync(record.DocumentId, IndexTestLibrary.Query(word), SearchMode.Smart, 1, token);
            var fragment = result.Candidates.Should().ContainSingle().Which.Fragment;
            fragment.Text.Should().Contain("completed payments");
            fragment.Location.PageStart.Should().Be(1);
        }
    }

    [Fact]
    [Trait("AC", "AC-02")]
    [Trait("Category", "Slow")]
    public async Task BuildAsync_FifteenHundredPagePdf_ReportsTimeMemoryAndSize()
    {
        var token = TestContext.Current.CancellationToken;
        const int pages = 1500;
        const int lines = 36;
        const string marker = "reconciliation";
        using var pdf = new PdfFixture();
        pdf.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            for (int number = 1; number <= pages; number++)
            {
                var page = builder.AddPage(PageSize.A4);
                for (int line = 0; line < lines; line++)
                {
                    string subject = number == 1401 && line == 10 ? marker : "account";
                    PdfFixture.AddLine(page, font, $"Page {number:D4}, line {line + 1:D2}: " +
                        $"The {subject} statement records each total monthly balance and payment.", 760 - 17 * line);
                }
            }
        });
        using var fixture = new IndexTestLibrary();
        using var monitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stopwatch = Stopwatch.StartNew();
        Task<long> peakSample = SampleWorkingSetAsync(monitorCancellation.Token);
        long extractedBytes = 0;
        DocumentRecord ready;
        try
        {
            var record = await fixture.Library.OpenAsync(pdf.Path, null, token);
            await using var extracted = await new PdfDocumentExtractor().ExtractAsync(pdf.Path, null, token);
            extracted.Metadata.PageCount.Should().Be(pages);
            var fragments = new HierarchicalFragmenter().FragmentAsync(record.DocumentId,
                CountTextAsync(extracted.ReadBlocksAsync(token), token), new ChunkingOptions(), token);
            ready = await fixture.PublishAsync(record with { Metadata = extracted.Metadata }, fragments, token);
        }
        finally
        {
            stopwatch.Stop();
            await monitorCancellation.CancelAsync();
            await peakSample;
        }

        long peakBytes = await peakSample;
        IndexStats stats = ready.Stats!;
        var result = await fixture.Index.FindCandidatesAsync(ready.DocumentId, IndexTestLibrary.Query(marker), SearchMode.Smart, 5, token);
        result.Candidates.Should().NotBeEmpty();
        result.Candidates[0].Fragment.Location.PageStart.Should().BeLessThanOrEqualTo(1401);
        result.Candidates[0].Fragment.Location.PageEnd.Should().BeGreaterThanOrEqualTo(1401);
        result.Candidates[0].Fragment.Text.Should().Contain(marker);
        extractedBytes.Should().BeGreaterThan(0);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"PDF {pages} pages, {stats.FragmentCount} fragments. End-to-end: {stopwatch.Elapsed.TotalSeconds:F2} s, " +
            $"writer (includes streamed extraction): {stats.BuildDuration.TotalSeconds:F2} s. "));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Peak working set during indexing (25 ms samples): {peakBytes / 1024d / 1024d:F2} MiB. " +
            $"Index: {stats.IndexSizeBytes} bytes, canonical extracted text: {extractedBytes} UTF-8 bytes, " +
            $"ratio: {(double)stats.IndexSizeBytes / extractedBytes:F3}x."));

        async IAsyncEnumerable<Block> CountTextAsync(
            IAsyncEnumerable<Block> blocks, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            bool first = true;
            await foreach (Block block in blocks.WithCancellation(cancellationToken))
            {
                extractedBytes += Encoding.UTF8.GetByteCount(block.Text) + (first ? 0 : 1);
                first = false;
                yield return block;
            }
        }
    }

    private static async Task<long> SampleWorkingSetAsync(CancellationToken cancellationToken)
    {
        using var process = Process.GetCurrentProcess();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
        long peak = process.WorkingSet64;
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                process.Refresh();
                peak = Math.Max(peak, process.WorkingSet64);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        return peak;
    }
}
