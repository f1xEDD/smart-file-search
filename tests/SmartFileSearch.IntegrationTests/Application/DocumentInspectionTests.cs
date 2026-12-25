using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.TestFixtures;
using UglyToad.PdfPig.Content;
using Xunit;
using Progress = SmartFileSearch.Application.Indexing.IndexingProgress;

namespace SmartFileSearch.IntegrationTests.ApplicationServices;

public sealed class DocumentInspectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InspectAsync_MissingOrNonFilePath_ReturnsSourceUnavailable(bool directory)
    {
        using var fixture = new ApplicationTestLibrary();
        var token = TestContext.Current.CancellationToken;
        string path = directory ? fixture.Paths.DataDirectory : Path.Combine(fixture.Paths.DataDirectory, "missing.txt");

        var inspection = await fixture.Documents.InspectAsync(path, token);

        Assert.Equal(DocumentErrorCode.SourceUnavailable, inspection.ErrorCode);
        Assert.Equal(directory, inspection.IsDirectory);
        Assert.Null(inspection.LastWriteUtc);
        Assert.Empty(await fixture.Documents.ListAsync(token));
    }

    [Fact]
    public async Task OpenOrIndexAsync_PdfAndTxt_ReportsPagesBytesAndFragmentCounts()
    {
        using var fixture = new ApplicationTestLibrary();
        using var pdf = new PdfFixture();
        var token = TestContext.Current.CancellationToken;
        const string text = "Calibration requires a reference sample with a documented reading.";
        pdf.Write(builder =>
        {
            var font = PdfFixture.LatinFont(builder);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, text, 600);
            PdfFixture.AddLine(builder.AddPage(PageSize.A4), font, text, 600);
        });
        string txt = await fixture.WriteTextAsync("sample.txt", text, token);
        var file = new FileInfo(txt);
        long bytes = file.Length;
        var inspection = await fixture.Documents.InspectAsync(txt, token);
        Assert.Equal((bytes, false, 32L * 1024 * 1024), (inspection.SizeBytes, inspection.IsLarge, inspection.EstimatedIndexBytes));
        Assert.Equal(new DateTimeOffset(file.LastWriteTimeUtc), inspection.LastWriteUtc);

        await VerifyAsync(pdf.Path, IndexingUnit.Pages, 2);
        await VerifyAsync(txt, IndexingUnit.Bytes, bytes);

        async Task VerifyAsync(string path, IndexingUnit unit, long total)
        {
            var updates = new List<Progress>();
            var outcome = await fixture.Documents.OpenOrIndexAsync(path, new(), new InlineProgress(updates.Add), token);

            Assert.Equal(IndexingStatus.Indexed, outcome.Status);
            Assert.Contains(updates, update => update.Stage == IndexingStage.Extracting && update.Unit == unit &&
                update.TotalUnits == total && update.ProcessedUnits == total);
            var stats = Assert.IsType<IndexStats>(outcome.Document?.Stats);
            var fragmenting = updates.Where(update => update.Stage == IndexingStage.Fragmenting).ToArray();
            Assert.NotEmpty(fragmenting);
            Assert.All(fragmenting.SkipLast(1), update => Assert.NotEqual(IndexingUnit.Fragments, update.Unit));
            Assert.Equal(IndexingUnit.Fragments, fragmenting[^1].Unit);
            Assert.Equal(stats.FragmentCount, fragmenting[^1].ProcessedUnits);
            Assert.Equal(stats.FragmentCount, fragmenting[^1].TotalUnits);
            Assert.Contains(updates, update => update.Stage == IndexingStage.Indexing && update.Unit == IndexingUnit.Fragments &&
                update.ProcessedUnits == stats.FragmentCount && update.TotalUnits == stats.FragmentCount);
        }
    }

    private sealed class InlineProgress(Action<Progress> report) : IProgress<Progress>
    {
        public void Report(Progress value) => report(value);
    }
}
