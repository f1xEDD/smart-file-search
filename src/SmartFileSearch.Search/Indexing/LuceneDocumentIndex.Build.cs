using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Lucene.Net.Index;
using Lucene.Net.Search.Similarities;
using Lucene.Net.Store;
using Lucene.Net.Util;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Search.Analysis;
using Directory = System.IO.Directory;

namespace SmartFileSearch.Search.Indexing;

public sealed partial class LuceneDocumentIndex
{
    public Task<IndexStats> BuildAsync(
        DocumentRecord document, IAsyncEnumerable<Fragment> fragments, IProgress<IndexingProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(fragments);
        return Task.Run(() => BuildCoreAsync(document, fragments, progress, cancellationToken), cancellationToken);
    }

    private async Task<IndexStats> BuildCoreAsync(
        DocumentRecord document, IAsyncEnumerable<Fragment> fragments, IProgress<IndexingProgress>? progress,
        CancellationToken cancellationToken)
    {
        Guid documentId = document.DocumentId;
        cancellationToken.ThrowIfCancellationRequested();
        using var writerLock = AcquireWriterLock(documentId);
        string finalPath = GetIndexPath(documentId);
        string stagingPath = finalPath + BuildingSuffix;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using (await AcquirePublicationLockAsync(documentId, cancellationToken).ConfigureAwait(false))
            {
                lock (ReaderGate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    RestorePreviousDirectory(finalPath);
                }
            }

            DeleteDirectory(stagingPath);
            Directory.CreateDirectory(stagingPath);
            var (fragmentCount, textBytes, textChars) =
                await WriteIndexAsync(document, fragments, stagingPath, progress, stopwatch, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(stagingPath, GenerationFile), Guid.NewGuid().ToString("N"),
                cancellationToken).ConfigureAwait(false);
            long indexSize = GetIndexSize(stagingPath);

            using var publicationLock = await AcquirePublicationLockAsync(documentId, cancellationToken).ConfigureAwait(false);
            lock (ReaderGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                if (!SourceMatches(document))
                {
                    throw new DocumentProcessingException(DocumentErrorCode.FileChangedDuringIndexing,
                        $"The source file changed during indexing: '{document.FilePath}'.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                PublishDirectory(stagingPath, finalPath);
            }

            return new IndexStats(fragmentCount, textBytes, indexSize, stopwatch.Elapsed, textChars);
        }
        catch (IOException exception) when (IsDiskFull(exception))
        {
            throw new DocumentProcessingException(DocumentErrorCode.InsufficientDiskSpace,
                $"There is insufficient disk space to build the index for '{document.FileName}'.", exception);
        }
        finally
        {
            DeleteDirectory(stagingPath);
        }
    }

    private static async Task<(int Count, long TextBytes, long TextChars)> WriteIndexAsync(
        DocumentRecord document, IAsyncEnumerable<Fragment> fragments, string stagingPath,
        IProgress<IndexingProgress>? progress, Stopwatch stopwatch, CancellationToken cancellationToken)
    {
        using var analyzer = new SearchAnalyzer();
        using var directory = FSDirectory.Open(new DirectoryInfo(stagingPath));
        using var writer = new IndexWriter(directory, new IndexWriterConfig(LuceneVersion.LUCENE_48, analyzer)
        {
            OpenMode = OpenMode.CREATE,
            Similarity = new BM25Similarity(1.2f, 0.75f)
        });

        int count = 0;
        long textBytes = 0;
        long textChars = 0;
        try
        {
            await foreach (Fragment fragment in fragments.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (fragment.DocumentId != document.DocumentId || fragment.FragmentId != count)
                {
                    throw new InvalidDataException("The index requires fragments in ordinal order for the same document.");
                }

                writer.AddDocument(FragmentFields.Encode(fragment));
                count++;
                textBytes += Encoding.UTF8.GetByteCount(fragment.Text);
                textChars = Math.Max(textChars, fragment.Location.CharEnd);
                progress?.Report(new IndexingProgress(IndexingStage.Indexing, count, null));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (count == 0)
            {
                throw new DocumentProcessingException(DocumentErrorCode.EmptyDocument, "The source contains no text to index.");
            }

            progress?.Report(new IndexingProgress(IndexingStage.Committing, 0, null));
            cancellationToken.ThrowIfCancellationRequested();
            var published = document with
            {
                IndexState = IndexState.Ready,
                IndexedAtUtc = DateTimeOffset.UtcNow,
                IndexSchemaVersion = FragmentFields.SchemaVersion,
                AnalyzerVersion = SearchFields.AnalyzerVersion,
                Stats = new IndexStats(count, textBytes, 0, stopwatch.Elapsed, textChars)
            };
            writer.SetCommitData(new Dictionary<string, string> { [RecordCommitKey] = JsonSerializer.Serialize(published) });
            writer.Commit();
        }
        catch
        {
            writer.Rollback();
            throw;
        }

        return (count, textBytes, textChars);
    }

    /// <summary>Checks the original source fingerprint captured before indexing.</summary>
    public static bool SourceMatches(DocumentRecord document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var source = new FileInfo(document.FilePath);
        return source.Exists && source.Length == document.SizeBytes && source.LastWriteTimeUtc == document.LastWriteUtc;
    }

    private static long GetIndexSize(string path) => new DirectoryInfo(path).EnumerateFiles().Sum(file => file.Length);

    private static void PublishDirectory(string stagingPath, string finalPath)
    {
        CloseReader(finalPath);
        string previousPath = finalPath + PreviousSuffix;
        if (Directory.Exists(finalPath))
        {
            Directory.Move(finalPath, previousPath);
        }

        try
        {
            Directory.Move(stagingPath, finalPath);
        }
        catch
        {
            RestorePreviousDirectory(finalPath);
            throw;
        }

        // Once published, a backup cleanup failure must not report the completed build as failed.
        try
        {
            DeleteDirectory(previousPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Startup recovery retries cleanup.
        }
    }

    private static void RestorePreviousDirectory(string finalPath)
    {
        string previousPath = finalPath + PreviousSuffix;
        if (Directory.Exists(previousPath))
        {
            if (Directory.Exists(finalPath))
            {
                DeleteDirectory(previousPath);
            }
            else
            {
                CloseReader(finalPath);
                Directory.Move(previousPath, finalPath);
            }
        }
    }

    private static bool IsDiskFull(IOException exception) => (exception.HResult & 0xffff) is 28 or 39 or 112;
}
