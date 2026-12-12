using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Options;
using SmartFileSearch.DocumentProcessing.Docx;
using SmartFileSearch.DocumentProcessing.Fragmentation;
using SmartFileSearch.DocumentProcessing.Markdown;
using SmartFileSearch.DocumentProcessing.Pdf;
using SmartFileSearch.DocumentProcessing.Text;
using SmartFileSearch.Infrastructure.Storage;
using SmartFileSearch.Search.Indexing;

using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Application.Library;

/// <summary>Dispatches by detected format and streams extraction into the atomic index writer.</summary>
public sealed class DocumentIndexingService(
    DocumentLibrary library, SqliteDocumentRegistry registry, IndexVersionProvider versions,
    LuceneDocumentIndex index)
{
    private static readonly Dictionary<FileFormat, IDocumentExtractor> Extractors =
        new IDocumentExtractor[] { new PdfDocumentExtractor(), new DocxDocumentExtractor(),
            new TxtDocumentExtractor(), new MarkdownDocumentExtractor() }.ToDictionary(extractor => extractor.Format);
    private readonly HierarchicalFragmenter _fragmenter = new();

    public async Task<DocumentIndexingResult> IndexAsync(string path, bool force, IProgress<IndexingProgress>? progress,
        CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        var document = await library.OpenAsync(path, progress, cancellationToken).ConfigureAwait(false);
        if (document.IndexState == IndexState.Ready && !force)
        {
            return new DocumentIndexingResult(document, true, elapsed.Elapsed, TimeSpan.Zero, 0, []);
        }

        var extraction = Stopwatch.StartNew();
        await using var extracted = await Extractors[document.Format].ExtractAsync(document.FilePath, progress, cancellationToken)
            .ConfigureAwait(false);
        extraction.Stop();
        var building = document with { IndexState = IndexState.Building };
        var source = building with { Metadata = extracted.Metadata };
        bool claimed = false;
        long textBytes = 0;
        long blocksRead = 0;
        IndexStats stats;
        try
        {
            stats = await index.BuildAsync(source, ReadFragmentsAsync(cancellationToken), progress, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            if (claimed)
            {
                // A forced rebuild can fail while the previous index is still usable.
                await registry.TrySaveAsync(document, building, CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }

        // Publication has already committed. Finish the registry update even if cancellation arrives now.
        var ready = source with
        {
            IndexState = IndexState.Ready,
            IndexSchemaVersion = versions.IndexSchemaVersion,
            AnalyzerVersion = versions.AnalyzerVersion,
            IndexedAtUtc = DateTimeOffset.UtcNow,
            Stats = stats
        };
        if (!await registry.TrySaveAsync(ready, building, CancellationToken.None).ConfigureAwait(false) &&
            !await registry.TrySaveAsync(ready, building with { IndexState = IndexState.Failed }, CancellationToken.None)
                .ConfigureAwait(false))
        {
            throw new DocumentProcessingException(DocumentErrorCode.FileChangedDuringIndexing,
                $"The library record changed during indexing: '{path}'.");
        }

        if (!await library.ValidateBuildSourceAsync(ready, CancellationToken.None).ConfigureAwait(false))
        {
            throw new DocumentProcessingException(DocumentErrorCode.FileChangedDuringIndexing,
                $"The source changed during indexing: '{path}'.");
        }

        return new DocumentIndexingResult(ready, false, elapsed.Elapsed, extraction.Elapsed, textBytes, extracted.Warnings);

        async IAsyncEnumerable<Fragment> ReadFragmentsAsync([EnumeratorCancellation] CancellationToken token)
        {
            // The Lucene writer holds its cross-process lock before it starts consuming this sequence.
            claimed = await registry.TrySaveAsync(building, document, token).ConfigureAwait(false);
            if (!claimed)
            {
                throw new DocumentProcessingException(DocumentErrorCode.IndexLocked,
                    $"The library record changed before indexing: '{path}'.");
            }

            await foreach (var fragment in _fragmenter.FragmentAsync(document.DocumentId, ReadBlocksAsync(token),
                               new ChunkingOptions(), token).ConfigureAwait(false))
            {
                yield return fragment;
            }
        }

        async IAsyncEnumerable<Block> ReadBlocksAsync([EnumeratorCancellation] CancellationToken token)
        {
            await using var reader = extracted.ReadBlocksAsync(token).GetAsyncEnumerator(token);
            while (true)
            {
                extraction.Start();
                bool hasBlock = await reader.MoveNextAsync().ConfigureAwait(false);
                extraction.Stop();
                if (!hasBlock)
                {
                    yield break;
                }

                var block = reader.Current;
                textBytes += Encoding.UTF8.GetByteCount(block.Text) + (blocksRead == 0 ? 0 : 1);
                progress?.Report(new IndexingProgress(IndexingStage.Fragmenting, ++blocksRead, null));
                yield return block;
            }
        }
    }
}
