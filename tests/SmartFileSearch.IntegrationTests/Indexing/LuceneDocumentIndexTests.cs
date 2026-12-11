using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using AwesomeAssertions;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Store;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Search.Analysis;
using SmartFileSearch.Search.Indexing;
using Xunit;
using Directory = System.IO.Directory;

namespace SmartFileSearch.IntegrationTests.Indexing;

public sealed class LuceneDocumentIndexTests
{
    [Fact]
    public async Task BuildAsync_StoredFragmentAndSearchFields_RoundTripAndExposePostings()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        const string original = "Оплата 😀 payments payments";
        DocumentRecord record = await fixture.OpenTextAsync(original, token);
        var location = new SourceLocation(0, original.Length, pageStart: 7, pageEnd: 8,
            regions: [new PdfRegion(7, -1.25, 2.125, 3.25, 4.75), new PdfRegion(8, 1, 2, 3, 4)]);
        Fragment[] fragments =
        [
            new(0, record.DocumentId, original, new SectionPath(["Глава \"1\"", "Payment"]),
                "Heading\nЗаголовки", location, null, 1, 4),
            new(1, record.DocumentId, "Heading", new SectionPath([]), "",
                new SourceLocation(original.Length + 1, original.Length + 8, lineStart: 4, lineEnd: 4, paragraphIndex: 0),
                0, null, 1)
        ];
        var stats = await fixture.Index.BuildAsync(record, Read(fragments), null, token);

        stats.FragmentCount.Should().Be(2);
        stats.ExtractedTextChars.Should().Be(original.Length + 8);
        stats.IndexedTextBytes.Should().Be(Encoding.UTF8.GetByteCount(original) + 7);
        stats.IndexSizeBytes.Should().Be(new DirectoryInfo(fixture.Paths.GetIndexDirectory(record.DocumentId))
            .EnumerateFiles().Sum(file => file.Length));
        var first = await fixture.Index.GetFragmentAsync(record.DocumentId, 0, token);
        first.Should().BeEquivalentTo(fragments[0], options => options.WithStrictOrdering());
        Encoding.UTF8.GetBytes(first!.Text).Should().Equal(Encoding.UTF8.GetBytes(original));
        (await fixture.Index.GetFragmentAsync(record.DocumentId, 1, token)).Should().BeEquivalentTo(fragments[1]);
        (await fixture.Index.GetFragmentAsync(record.DocumentId, 2, token)).Should().BeNull();

        var exact = new Term(SearchFields.Exact, "payments");
        (await fixture.Index.GetNumDocsAsync(record.DocumentId, token)).Should().Be(2);
        (await fixture.Index.GetDocFreqAsync(record.DocumentId, exact, token)).Should().Be(1);
        (await fixture.Index.GetTotalTermFreqAsync(record.DocumentId, exact, token)).Should().Be(2);
        var selected = await fixture.Index.SearchAsync(record.DocumentId, new TermQuery(exact), 1, token);
        selected.Should().ContainSingle().Which.Fragment.FragmentId.Should().Be(0);

        using var directory = FSDirectory.Open(new DirectoryInfo(fixture.Paths.GetIndexDirectory(record.DocumentId)));
        using var reader = DirectoryReader.Open(directory);
        var fields = MultiFields.GetMergedFieldInfos(reader);
        fixture.Versions.IndexSchemaVersion.Should().Be(3);
        foreach (var name in new[] { SearchFields.Exact, SearchFields.Stem, SearchFields.Lemma,
                     SearchFields.Heading, SearchFields.HeadingLemma })
        {
            var field = fields.FieldInfo(name);
            field.IndexOptions.Should().Be(IndexOptions.DOCS_AND_FREQS_AND_POSITIONS);
            field.HasVectors.Should().BeFalse();
        }

        var ngram = fields.FieldInfo(SearchFields.Ngram);
        ngram.IndexOptions.Should().Be(IndexOptions.DOCS_AND_FREQS);
        ngram.HasNorms.Should().BeFalse();
        ngram.HasVectors.Should().BeFalse();
    }

    [Fact]
    public async Task FindCandidatesAsync_ExpansionAndMorphologicalExclusion_SelectsTopBm25Hit()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("original", token);
        await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId,
            "payments payments", "payments legal disputes", "unrelated", "payments"), token);
        var query = new ParsedQuery(
            [new Concept("transaction", ConceptKind.Term, false, [new QueryExpansion("payment", MatchKind.Synonym, 0.8)])],
            [new Concept("dispute", ConceptKind.Term, false, [])]);

        var result = await fixture.Index.FindCandidatesAsync(record.DocumentId, query, SearchMode.Smart, 1, token);
        result.Candidates.Should().ContainSingle().Which.Fragment.FragmentId.Should().Be(0);
        result.Candidates[0].Bm25Score.Should().BeGreaterThan(0);
        result.ConceptIdfWeights.Should().ContainSingle().Which.Should().BeApproximately(Math.Log(1 + 3.5 / 1.5), 0.000001);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-15")]
    public async Task BuildAsync_MidstreamFailureOrCancellation_PreservesReadyIndex(bool cancel)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var record = await fixture.OpenTextAsync("stable source", token);
        await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "original"), token);
        (await fixture.Index.GetFragmentAsync(record.DocumentId, 0, token))!.Text.Should().Be("original");
        var reports = new List<IndexingProgress>();
        var stopwatch = new Stopwatch();
        var progress = new InlineProgress<IndexingProgress>(update =>
        {
            reports.Add(update);
            if (cancel && update.ProcessedUnits == 1 && update.Stage == IndexingStage.Indexing)
            {
                stopwatch.Start();
                cancellation.Cancel();
            }
        });
        var first = new Fragment(0, record.DocumentId, "replacement", new SectionPath([]), "",
            new SourceLocation(0, 11), null, 1, 1);

        Func<Task> build = () => fixture.Index.BuildAsync(record, Interrupted(first), progress, cancellation.Token);
        if (cancel)
        {
            await build.Should().ThrowAsync<OperationCanceledException>();
            stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
        }
        else
        {
            await build.Should().ThrowAsync<InvalidOperationException>().WithMessage("stream failed");
        }

        reports.Should().ContainSingle().Which.Should().Be(new IndexingProgress(IndexingStage.Indexing, 1, null));
        Directory.Exists(fixture.StagePath(record.DocumentId)).Should().BeFalse();
        (await fixture.Index.GetFragmentAsync(record.DocumentId, 0, token))!.Text.Should().Be("original");

        async IAsyncEnumerable<Fragment> Interrupted(Fragment fragment, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return fragment;
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("stream failed");
        }
    }

    [Fact]
    [Trait("AC", "AC-26")]
    public async Task BuildAsync_CachedReaderAndChangedSource_PublishesReplacement()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        using var otherReader = new LuceneDocumentIndex(fixture.Paths.IndexesDirectory);
        var opened = await fixture.OpenTextAsync("first", token);
        var ready = await fixture.PublishAsync(opened, IndexTestLibrary.Fragments(opened.DocumentId, "initial"), token);
        (await otherReader.GetFragmentAsync(opened.DocumentId, 0, token))!.Text.Should().Be("initial");

        var changed = await fixture.OpenTextAsync("different source text", token);
        changed.IndexState.Should().Be(IndexState.Stale);
        changed.DocumentId.Should().Be(ready.DocumentId);
        changed.ContentSha256.Should().NotBe(ready.ContentSha256);
        (await otherReader.GetFragmentAsync(opened.DocumentId, 0, token))!.Text.Should().Be("initial");

        await fixture.PublishAsync(changed, IndexTestLibrary.Fragments(changed.DocumentId, "replacement"), token);
        (await otherReader.GetFragmentAsync(opened.DocumentId, 0, token))!.Text.Should().Be("replacement");
        Directory.Exists(fixture.StagePath(opened.DocumentId)).Should().BeFalse();
        Directory.Exists(fixture.Paths.GetIndexDirectory(opened.DocumentId) + ".previous").Should().BeFalse();
    }

    [Fact]
    public async Task BuildAsync_ExistingNativeWriteLock_RejectsSecondWriterAndLeavesStaging()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("source", token);
        string lockDirectory = Path.Combine(fixture.Paths.IndexesDirectory, ".locks");
        Directory.CreateDirectory(lockDirectory);
        string lockPath = Path.Combine(lockDirectory, $"{record.DocumentId:D}.write.lock");
        using var held = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Directory.CreateDirectory(fixture.StagePath(record.DocumentId));
        await fixture.Library.UpdateAsync(record with { IndexState = IndexState.Building }, token);

        Func<Task> act = () => fixture.Index.BuildAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "try"), null, token);

        (await act.Should().ThrowAsync<DocumentProcessingException>()).Which.Code.Should().Be(DocumentErrorCode.IndexLocked);
        await fixture.Library.RecoverInterruptedBuildsAsync(token);
        (await fixture.Library.GetAsync(record.DocumentId, token))!.IndexState.Should().Be(IndexState.Building);
        Directory.Exists(fixture.StagePath(record.DocumentId)).Should().BeTrue();
    }

    [Fact]
    public async Task BuildAsync_SourceChangesBeforePublication_PreservesOldIndexAndMarksStale()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("source", token);
        var ready = await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "original"), token);
        var progress = new InlineProgress<IndexingProgress>(update =>
        {
            if (update.Stage == IndexingStage.Committing)
            {
                File.AppendAllText(fixture.SourcePath, " changed");
            }
        });

        Func<Task> act = () => fixture.Index.BuildAsync(ready,
            IndexTestLibrary.Fragments(record.DocumentId, "discarded"), progress, token);

        (await act.Should().ThrowAsync<DocumentProcessingException>()).Which.Code.Should().Be(DocumentErrorCode.FileChangedDuringIndexing);
        (await fixture.Library.ValidateBuildSourceAsync(ready, token)).Should().BeFalse();
        (await fixture.Library.GetAsync(record.DocumentId, token))!.IndexState.Should().Be(IndexState.Stale);
        (await fixture.Index.GetFragmentAsync(record.DocumentId, 0, token))!.Text.Should().Be("original");
        Directory.Exists(fixture.StagePath(record.DocumentId)).Should().BeFalse();
    }

    private static async IAsyncEnumerable<Fragment> Read(IEnumerable<Fragment> fragments)
    {
        await Task.Yield();
        foreach (var fragment in fragments)
        {
            yield return fragment;
        }
    }
}
