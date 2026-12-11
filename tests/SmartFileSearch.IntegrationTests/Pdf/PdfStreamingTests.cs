using System.Diagnostics;
using AwesomeAssertions;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.DocumentProcessing.Pdf;
using SmartFileSearch.TestFixtures;
using UglyToad.PdfPig.Content;
using Xunit;

namespace SmartFileSearch.IntegrationTests.Pdf;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PdfStreamingMemoryTestsDefinition
{
    public const string Name = "PDF streaming memory";
}

[Collection(PdfStreamingMemoryTestsDefinition.Name)]
public sealed class PdfStreamingTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("AC", "AC-02")]
    [Trait("AC", "AC-10")]
    public Task ReadBlocksAsync_ThreeHundredPages_CoversAllPagesWithBoundedManagedGrowth() =>
        AssertStreamingAsync(300, TestContext.Current.CancellationToken);

    [Fact]
    [Trait("AC", "AC-02")]
    [Trait("AC", "AC-10")]
    [Trait("Category", "Slow")]
    public Task ReadBlocksAsync_FifteenHundredPages_CoversAllPagesWithBoundedManagedGrowth() =>
        AssertStreamingAsync(1500, TestContext.Current.CancellationToken);

    private async Task AssertStreamingAsync(int pageCount, CancellationToken cancellationToken)
    {
        const int linesPerPage = 36;
        const long growthLimit = 50 * 1024 * 1024;
        const long slopeLimit = 10 * 1024 * 1024;
        using var fixture = new PdfFixture();
        fixture.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            for (int pageNumber = 1; pageNumber <= pageCount; pageNumber++)
            {
                var page = builder.AddPage(PageSize.A4);
                for (int line = 0; line < linesPerPage; line++)
                {
                    PdfFixture.AddLine(page, font, $"Page {pageNumber:D3}, line {line + 1:D2}: " +
                        "The account statement records the balance and payment for each month.", 760 - 17 * line);
                }
            }
        });
        long baseline = GC.GetTotalMemory(forceFullCollection: true);
        long midStream = 0;
        long endStream = 0;
        long expectedStart = 0;
        var seen = new bool[pageCount];
        int blocks = 0;
        var stopwatch = Stopwatch.StartNew();
        using var process = Process.GetCurrentProcess();

        await using (var document = await new PdfDocumentExtractor().ExtractAsync(fixture.Path, null, cancellationToken))
        {
            document.Metadata.PageCount.Should().Be(pageCount);
            await foreach (Block block in document.ReadBlocksAsync(cancellationToken))
            {
                int page = block.Location.PageStart!.Value;
                if (!seen[page - 1] && page == pageCount / 2)
                {
                    midStream = GC.GetTotalMemory(forceFullCollection: true);
                }

                if (!seen[page - 1] && page == pageCount)
                {
                    endStream = GC.GetTotalMemory(forceFullCollection: true);
                }

                seen[page - 1] = true;
                blocks++;
                block.Location.PageEnd.Should().Be(page);
                block.Location.CharStart.Should().Be(expectedStart);
                block.Location.CharEnd.Should().Be(expectedStart + block.Text.Length);
                expectedStart = block.Location.CharEnd + 1;
                block.Text.Should().Contain($"Page {page:D3},");
            }

            document.Warnings.Should().BeEmpty();
        }

        stopwatch.Stop();
        long afterDisposal = GC.GetTotalMemory(forceFullCollection: true);

        seen.Should().OnlyContain(wasSeen => wasSeen);
        blocks.Should().BeGreaterThanOrEqualTo(pageCount);
        midStream.Should().BeGreaterThan(0);
        endStream.Should().BeGreaterThan(0);
        (Math.Max(midStream, endStream) - baseline).Should().BeLessThan(growthLimit);
        (afterDisposal - baseline).Should().BeLessThan(growthLimit);

        output.WriteLine($"Pages: {pageCount}, blocks: {blocks}, elapsed: {stopwatch.Elapsed.TotalSeconds:F2} s, " +
            $"throughput: {pageCount / stopwatch.Elapsed.TotalSeconds:F1} pages/s");
        output.WriteLine($"Managed growth: midpoint {ToMiB(midStream - baseline):F2} MiB, " +
            $"last page {ToMiB(endStream - baseline):F2} MiB, slope {ToMiB(endStream - midStream):F2} MiB, " +
            $"after disposal {ToMiB(afterDisposal - baseline):F2} MiB");
        process.Refresh();
        output.WriteLine($"Peak working set (test process): {ToMiB(process.PeakWorkingSet64):F2} MiB");
        (endStream - midStream).Should().BeLessThan(slopeLimit);
    }

    private static double ToMiB(long bytes) => bytes / 1024d / 1024d;
}
