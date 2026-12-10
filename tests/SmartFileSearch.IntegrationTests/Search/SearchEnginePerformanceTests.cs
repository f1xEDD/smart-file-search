using AwesomeAssertions;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.DocumentProcessing.Fragmentation;
using SmartFileSearch.DocumentProcessing.Pdf;
using SmartFileSearch.IntegrationTests.Indexing;
using SmartFileSearch.Search.Engine;
using SmartFileSearch.TestFixtures;
using UglyToad.PdfPig.Content;
using Xunit;

namespace SmartFileSearch.IntegrationTests.Search;

[Collection(IndexReaderCacheTestsDefinition.Name)]
public sealed class SearchEnginePerformanceTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("AC", "AC-31")]
    [Trait("Category", "Slow")]
    public async Task SearchAsync_FiftyDistinctSmartQueriesOnWarm1500PageIndex_MeetsP95Budget()
    {
        const int pageCount = 1500;
        var token = TestContext.Current.CancellationToken;
        using var pdf = new PdfFixture();
        pdf.Write(builder =>
        {
            string fontPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "..", "..", "..", "..", "fixtures", "fonts", "DejaVuSans.ttf"));
            var font = builder.AddTrueTypeFont(File.ReadAllBytes(fontPath));
            string[] lines =
            [
                "При успешном проведении платежа и отсутствии выдачи продукции инициируется возврат денежных средств.",
                "Банковская карта клиента используется для оплаты товара через вендинговый автомат у входа в здание.",
                "Терминал проверяет реквизиты эквайринга и формирует электронный чек для каждого клиента после оплаты заказа.",
                "The vending machine records successful payments and sends a receipt for each transaction to the customer.",
                "Сотрудник проверяет технические требования ISO 9001 и сопоставляет номер операции с журналом терминала."
            ];
            for (int pageNumber = 0; pageNumber < pageCount; pageNumber++)
            {
                token.ThrowIfCancellationRequested();
                var page = builder.AddPage(PageSize.A4);
                for (int line = 0; line < 24; line++)
                {
                    string text = FormattableString.Invariant(
                        $"{pageNumber + 1:D4}-{line + 1:D2} ERR-{1020 + pageNumber % 10} {lines[(pageNumber + line) % lines.Length]}");
                    PdfFixture.AddLine(page, font, text, 790 - 26 * line, size: 8);
                }
            }
        });

        using var fixture = new IndexTestLibrary();
        var document = await fixture.Library.OpenAsync(pdf.Path, null, token);
        await using var extracted = await new PdfDocumentExtractor().ExtractAsync(pdf.Path, null, token);
        extracted.Metadata.PageCount.Should().Be(pageCount);
        var fragments = new HierarchicalFragmenter().FragmentAsync(document.DocumentId, extracted.ReadBlocksAsync(token),
            new ChunkingOptions(), token);
        var indexed = await fixture.PublishAsync(document with { Metadata = extracted.Metadata }, fragments, token);
        indexed.Stats!.FragmentCount.Should().BeGreaterThanOrEqualTo(pageCount / 2);

        using var provider = SearchEngineTests.DemoProvider();
        var engine = new SearchEngine(fixture.Index, provider);
        string[] templates =
        [
            "оплата прошла, но товар не выдан",
            "эквайрнг ошибка терминала",
            "payment refund transaction",
            "\"возврат денежных средств\" клиенту",
            "банковская карта -архив"
        ];
        var queries = (from template in templates
                       from number in Enumerable.Range(1020, 10)
                       select new SearchQuery(FormattableString.Invariant($"{template} ERR-{number}"))).ToArray();
        queries.Select(query => query.Text).Distinct(StringComparer.Ordinal).Should().HaveCount(50);
        foreach (var query in queries.Where((_, index) => index % 10 == 0))
        {
            await engine.SearchAsync(indexed.DocumentId, query, token);
        }

        var samples = new List<SearchDiagnostics>(queries.Length);
        int answered = 0;
        foreach (var query in queries)
        {
            var response = await engine.SearchAsync(indexed.DocumentId, query, token);
            answered += response.NoRelevantResults ? 0 : 1;
            samples.Add(response.Diagnostics);
        }

        output.WriteLine($"{pageCount} PDF pages, {indexed.Stats.FragmentCount} fragments, {queries.Length} Smart queries, {answered} with results");
        double p95 = Report("SearchAsync", item => item.Total);
        Report("Candidate selection", item => item.CandidateSelection);
        Report("Ranking", item => item.Ranking);
        Report("Parsing + expansion", item => item.Parsing + item.Expansion);
        answered.Should().BeGreaterThanOrEqualTo(30);
        p95.Should().BeLessThanOrEqualTo(500);

        double Report(string label, Func<SearchDiagnostics, TimeSpan> selector)
        {
            double[] durations = [.. samples.Select(sample => selector(sample).TotalMilliseconds).Order()];
            double median = durations[(int)Math.Ceiling(durations.Length * 0.50) - 1];
            double percentile95 = durations[(int)Math.Ceiling(durations.Length * 0.95) - 1];
            output.WriteLine(FormattableString.Invariant(
                $"{label}: p50 {median:F2} ms, p95 {percentile95:F2} ms, max {durations[^1]:F2} ms"));
            return percentile95;
        }
    }
}
