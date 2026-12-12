using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Fixtures;
using SmartFileSearch.Search.Engine;
using SmartFileSearch.Search.Indexing;
using SmartFileSearch.Search.Thesaurus;
using Xunit;

using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.SearchQualityTests;

public sealed class Ac06CalibrationTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("AC", "AC-06")]
    public async Task SearchAsync_HardenedCorpusCalibration_RecordsRanksAndFindsAnswerForThreeQueries()
    {
        string[] corpus =
        [
            .. Ac06Corpus.CreateOriginal(),
            "Оплата прошла, товар выдан покупателю, чек напечатан.",
            "Если оплата прошла, автомат выдаёт товар в лоток выдачи.",
            "Товар не был выдан, потому что оплата не прошла.",
            "Оплата товара прошла через терминал, товар выдан без задержки.",
            "Платёж за продукцию прошёл, продукция выдана со склада.",
            "Оплата не прошла: товар остаётся в автомате, выдача не производится.",
            "Если товар не выдан, оператор проверяет оплату в журнале.",
            "Проведение платежа за товар и выдача товара фиксируются в журнале."
        ];

        var storage = Directory.CreateTempSubdirectory("sfs-ac06-");
        try
        {
            using var index = new LuceneDocumentIndex(Path.Combine(storage.FullName, "indexes"));
            using var provider = new FileThesaurusProvider(
                Path.Combine(AppContext.BaseDirectory, "dictionaries", "thesaurus", "demo-payments.json"), []);
            var token = TestContext.Current.CancellationToken;
            Guid documentId = await BuildIndexAsync(index, storage.FullName, corpus, token);
            var engine = new SearchEngine(index, provider);

            const string firstParaphrase = "Что будет, если оплата прошла, а товар не выдан?";
            const string secondParaphrase = "Платёж прошёл, но продукция не выдана — что делать?";
            const string thirdParaphrase = "что делать если деньги списали а товар не выдали";
            int originalRank = await RecordRankAsync(engine, documentId, Ac06Corpus.Question, token);
            int firstParaphraseRank = await RecordRankAsync(engine, documentId, firstParaphrase, token);
            int secondParaphraseRank = await RecordRankAsync(engine, documentId, secondParaphrase, token);
            await RecordRankAsync(engine, documentId, thirdParaphrase, token);

            originalRank.Should().BePositive("the answer should appear for «{0}»", Ac06Corpus.Question);
            firstParaphraseRank.Should().BePositive("the answer should appear for «{0}»", firstParaphrase);
            secondParaphraseRank.Should().BePositive("the answer should appear for «{0}»", secondParaphrase);
        }
        finally
        {
            storage.Delete(recursive: true);
        }
    }

    private async Task<int> RecordRankAsync(SearchEngine engine, Guid documentId, string question,
        CancellationToken cancellationToken)
    {
        var response = await engine.SearchAsync(documentId, new SearchQuery(question, Sensitivity: SearchSensitivity.Medium),
            cancellationToken);
        int answerIndex = Array.FindIndex(response.Results.ToArray(), result => result.Text == Ac06Corpus.Answer);
        int rank = answerIndex + 1;
        string answerRank = rank == 0 ? "not found" : rank.ToString(System.Globalization.CultureInfo.InvariantCulture);
        output.WriteLine($"«{question}» — answer rank {answerRank}, {response.Results.Length} results.");
        WriteScore("Answer", rank > 0 ? response.Results[answerIndex] : null);
        WriteScore("3rd result", response.Results.Length >= 3 ? response.Results[2] : null);
        return rank;
    }

    private void WriteScore(string label, SearchResult? result)
    {
        if (result is null)
        {
            output.WriteLine($"{label}: not found.");
            return;
        }

        var evidence = result.Explanation;
        output.WriteLine($"{label}: {result.Score:F4} (BM25 {evidence.Bm25Contribution:F4}, " +
            $"coverage {evidence.CoverageContribution:F4}, phrase {evidence.PhraseContribution:F4}, " +
            $"proximity {evidence.ProximityContribution:F4}, heading {evidence.HeadingContribution:F4}, " +
            $"negation {evidence.NegationContribution:F4}, typo penalty {evidence.TypoPenalty:F4}) — {result.Text}");
    }

    private static async Task<Guid> BuildIndexAsync(LuceneDocumentIndex index, string directory, string[] corpus,
        CancellationToken cancellationToken)
    {
        string path = Path.Combine(directory, "corpus.txt");
        byte[] source = Encoding.UTF8.GetBytes(string.Join('\n', corpus));
        await File.WriteAllBytesAsync(path, source, cancellationToken);
        var versions = new IndexVersionProvider();
        var document = new DocumentRecord(Guid.NewGuid(), path, Path.GetFileName(path), source.Length,
            File.GetLastWriteTimeUtc(path), Convert.ToHexString(SHA256.HashData(source)), FileFormat.Txt,
            new DocumentMetadata(), IndexState.Building, versions.IndexSchemaVersion, versions.AnalyzerVersion, null, null);
        await index.BuildAsync(document, CreateFragments(document.DocumentId, corpus), null, cancellationToken);
        return document.DocumentId;
    }

    private static async IAsyncEnumerable<Fragment> CreateFragments(Guid documentId, string[] corpus)
    {
        await Task.Yield();
        long offset = 0;
        for (int i = 0; i < corpus.Length; i++)
        {
            string text = corpus[i];
            long end = offset + text.Length;
            yield return new Fragment(i, documentId, text, new SectionPath([]), "",
                new SourceLocation(offset, end), i == 0 ? null : i - 1, i == corpus.Length - 1 ? null : i + 1,
                text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
            offset = end + 1;
        }
    }
}
