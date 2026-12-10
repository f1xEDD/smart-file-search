using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using AwesomeAssertions;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.DocumentProcessing.Fragmentation;
using SmartFileSearch.DocumentProcessing.Pdf;
using SmartFileSearch.TestFixtures;
using UglyToad.PdfPig.Content;
using Xunit;

namespace SmartFileSearch.IntegrationTests.Indexing;

[Collection(IndexReaderCacheTestsDefinition.Name)]
public sealed class RussianIndexSizeTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task BuildAsync_TwoHundredPageRussianPdf_ReportsSizeRatio()
    {
        var token = TestContext.Current.CancellationToken;
        const int pageCount = 200;
        using var pdf = new PdfFixture();
        pdf.Write(builder =>
        {
            string fontPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "..", "..", "..", "..", "fixtures", "fonts", "DejaVuSans.ttf"));
            var font = builder.AddTrueTypeFont(File.ReadAllBytes(fontPath));
            var random = new Random(705);
            for (int number = 1; number <= pageCount; number++)
            {
                token.ThrowIfCancellationRequested();
                var page = builder.AddPage(PageSize.A4);
                PdfFixture.AddLine(page, font, FormattableString.Invariant($"Раздел {number:D3}. Обработка документов"), 760);
                for (int line = 1; line <= 36; line++)
                {
                    string text = GenerateSentence(random);
                    PdfFixture.AddLine(page, font, text, 760 - 17 * line, size: 9);
                }
            }
        });

        using var fixture = new IndexTestLibrary();
        var record = await fixture.Library.OpenAsync(pdf.Path, null, token);
        await using var extracted = await new PdfDocumentExtractor().ExtractAsync(pdf.Path, null, token);
        extracted.Metadata.PageCount.Should().Be(pageCount);
        long canonicalBytes = 0;
        var blocks = CountBytesAsync(extracted.ReadBlocksAsync(token), token);
        var fragments = new HierarchicalFragmenter().FragmentAsync(record.DocumentId, blocks, new ChunkingOptions(), token);
        var stats = await fixture.Index.BuildAsync(record with { Metadata = extracted.Metadata }, fragments, null, token);
        var matches = await fixture.Index.FindCandidatesAsync(record.DocumentId, IndexTestLibrary.Query("платежа"),
            SearchMode.Smart, 5, token);

        canonicalBytes.Should().BeGreaterThan(500_000);
        stats.IndexSizeBytes.Should().BeGreaterThan(0);
        matches.Candidates.Should().NotBeEmpty();
        double ratio = (double)stats.IndexSizeBytes / canonicalBytes;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"RU PDF: {pageCount} pages, {stats.FragmentCount} fragments, {canonicalBytes} UTF-8 text bytes; " +
            $"{stats.IndexSizeBytes} index bytes; ratio: {ratio:F3}x."));
        ratio.Should().BeLessThanOrEqualTo(3.0);

        async IAsyncEnumerable<Block> CountBytesAsync(IAsyncEnumerable<Block> source,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            bool first = true;
            await foreach (var block in source.WithCancellation(cancellationToken))
            {
                canonicalBytes += Encoding.UTF8.GetByteCount(block.Text) + (first ? 0 : 1);
                first = false;
                yield return block;
            }
        }
    }

    private static readonly string[] Subjects =
    [
        "Бухгалтер", "Оператор", "Сотрудник склада", "Клиент", "Поставщик", "Руководитель отдела",
        "Уполномоченный представитель", "Специалист службы поддержки", "Ответственный исполнитель"
    ];

    private static readonly string[] Actions =
    [
        "проверяет реквизиты платежа", "подтверждает получение заказа", "уточняет условия договора",
        "регистрирует заявление", "исправляет расхождения в отчете", "рассчитывает сумму возврата",
        "обновляет сведения о поставке", "согласовывает размер комиссии", "рассматривает обращение",
        "проверяет полномочия получателя", "закрывает претензию", "переносит срок доставки",
        "сохраняет электронную квитанцию", "сверяет стоимость продукции", "проверяет состояние расчетов"
    ];

    private static readonly string[] Conditions =
    [
        "после получения уведомления", "при поступлении денежных средств", "до установленного срока",
        "по запросу другой стороны", "в течение рабочего дня", "после проверки документов",
        "при обнаружении ошибки", "в соответствии с договором", "при первом обращении",
        "до отправления товара", "после окончания расчетного периода"
    ];

    private static string GenerateSentence(Random random) =>
        $"{Subjects[random.Next(Subjects.Length)]} {Actions[random.Next(Actions.Length)]} " +
        $"{Conditions[random.Next(Conditions.Length)]}.";
}
