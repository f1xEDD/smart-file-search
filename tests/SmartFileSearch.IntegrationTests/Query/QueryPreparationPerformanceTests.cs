using System.Diagnostics;
using AwesomeAssertions;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.DocumentProcessing.Fragmentation;
using SmartFileSearch.DocumentProcessing.Pdf;
using SmartFileSearch.IntegrationTests.Indexing;
using SmartFileSearch.Search.Indexing;
using SmartFileSearch.Search.Query;
using SmartFileSearch.TestFixtures;
using UglyToad.PdfPig.Content;
using Xunit;

namespace SmartFileSearch.IntegrationTests.Query;

[Collection(IndexReaderCacheTestsDefinition.Name)]
public sealed class QueryPreparationPerformanceTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task Prepare_NormalAndPathologicalQueriesOnWarmIndex_StayWithinP95Budget()
    {
        const int pages = 1500;
        const int linesPerPage = 18;
        const int samples = 500;
        var token = TestContext.Current.CancellationToken;
        using var pdf = new PdfFixture();
        pdf.Write(builder =>
        {
            string fontPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "..", "..", "..", "..", "fixtures", "fonts", "DejaVuSans.ttf"));
            var font = builder.AddTrueTypeFont(File.ReadAllBytes(fontPath));
            string[] lines =
            [
                "При успешном проведении платежа и отсутствии выдачи продукции инициируется возврат.",
                "Банковская карта клиента используется для оплаты товара через вендинговый автомат.",
                "Терминал проверяет реквизиты эквайринга и формирует электронный чек для клиента.",
                "The vending machine records successful payments and sends a receipt for each transaction.",
                "Сотрудник проверяет технические требования ISO 9001 и сопоставляет код ERR-1024."
            ];
            for (int pageNumber = 0; pageNumber < pages; pageNumber++)
            {
                token.ThrowIfCancellationRequested();
                var page = builder.AddPage(PageSize.A4);
                for (int line = 0; line < linesPerPage; line++)
                {
                    string text = FormattableString.Invariant(
                        $"{pageNumber + 1:D4}-{line + 1:D2} {lines[(pageNumber + line) % lines.Length]}");
                    PdfFixture.AddLine(page, font, text, 760 - 17 * line, size: 9);
                }
            }
        });

        using var fixture = new IndexTestLibrary();
        var record = await fixture.Library.OpenAsync(pdf.Path, null, token);
        await using var extracted = await new PdfDocumentExtractor().ExtractAsync(pdf.Path, null, token);
        extracted.Metadata.PageCount.Should().Be(pages);
        var fragments = new HierarchicalFragmenter().FragmentAsync(record.DocumentId, extracted.ReadBlocksAsync(token),
            new ChunkingOptions(), token);
        var indexed = await fixture.PublishAsync(record with { Metadata = extracted.Metadata }, fragments, token);
        indexed.Stats!.FragmentCount.Should().BeGreaterThan(0);

        using var provider = QueryPipelineTests.DemoProvider();
        var thesaurus = await provider.GetSnapshotAsync(token);
        var options = new SearchOptions();
        var parser = new QueryParser(options);
        var pipeline = new QueryPipeline(fixture.Index, options);
        SearchQuery[] queries =
        [
            new("Что происходит, если оплата прошла, но товар не был выдан?"),
            new("эквайрнг ошибка терминала"),
            new("payment refund transaction"),
            new("ISO 9001 ERR-1024"),
            new("банковская карта -эквайринг"),
            new("\"возврат денежных средств\" клиенту", SearchMode.Exact),
            new("unrecognizd reconcilation"),
            new("ВА банковская карта клиенту")
        ];
        var longPhrase = new SearchQuery("\"" + string.Join(' ', Enumerable.Repeat("оплата", 5000)) + "\"");
        var misspellings = Enumerable.Range(0, 64)
            .Select(i => $"эквайрин{(char)('б' + i / 8)}{(char)('б' + i % 8)}").ToArray();
        var manyMisspellings = new SearchQuery(string.Join(' ', misspellings));
        var correctableMisspellings = new SearchQuery(string.Join(' ', misspellings.Take(24)));

        var measurements = await fixture.Index.WithSnapshotAsync(indexed.DocumentId, snapshot =>
        {
            Prepare(longPhrase).Notices.Should().ContainSingle().Which.Code.Should().Be(QueryNoticeCode.Truncated);
            Prepare(manyMisspellings).Concepts.Should().HaveCount(64);
            Prepare(correctableMisspellings).Notices.Should().Contain(notice => notice.Code == QueryNoticeCode.TypoCorrected);

            return (Normal: Measure(queries, samples), LongPhrase: Measure([longPhrase], 100),
                ManyMisspellings: Measure([manyMisspellings], 100), Correctable: Measure([correctableMisspellings], 100));

            double[] Measure(SearchQuery[] inputs, int count)
            {
                for (int i = 0; i < inputs.Length * 16; i++)
                {
                    Prepare(inputs[i % inputs.Length]);
                }

                var ticks = new double[count];
                for (int i = 0; i < ticks.Length; i++)
                {
                    long start = Stopwatch.GetTimestamp();
                    Prepare(inputs[i % inputs.Length]);
                    ticks[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }

                return ticks;
            }

            ParsedQuery Prepare(SearchQuery query)
            {
                var context = new ExpansionContext(indexed.DocumentId, query.Mode, thesaurus);
                ParsedQuery parsed = parser.Parse(query, thesaurus, token);
                ParsedQuery expanded = pipeline.Expand(context, parsed, snapshot.Reader, token);
                _ = CandidateQuery.Build(expanded, query.Mode, options, token);
                return expanded;
            }
        }, token);

        output.WriteLine(FormattableString.Invariant(
            $"Parse + expand + build: {pages} PDF pages, {indexed.Stats.FragmentCount} indexed fragments."));
        Report("8 normal queries", measurements.Normal).Should().BeLessThanOrEqualTo(50);
        Report("5000-token phrase", measurements.LongPhrase).Should().BeLessThanOrEqualTo(50);
        Report("64 distinct misspellings", measurements.ManyMisspellings).Should().BeLessThanOrEqualTo(50);
        _ = Report("24 distinct misspellings with retained corrections", measurements.Correctable);

        double Report(string label, double[] elapsed)
        {
            Array.Sort(elapsed);
            double p50 = elapsed[(int)Math.Ceiling(elapsed.Length * 0.50) - 1];
            double p95 = elapsed[(int)Math.Ceiling(elapsed.Length * 0.95) - 1];
            output.WriteLine(FormattableString.Invariant(
                $"{label}, {elapsed.Length} warm samples, p50 {p50:F3} ms, p95 {p95:F3} ms, max {elapsed[^1]:F3} ms."));
            return p95;
        }
    }
}
