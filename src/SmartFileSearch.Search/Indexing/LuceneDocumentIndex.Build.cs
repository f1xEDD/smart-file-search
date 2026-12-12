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
    internal Action<string, string> MoveDirectory { get; init; } = Directory.Move;
    internal InfoStream? WriterInfoStream { get; init; }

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
        long observedTextBytes = 0;
        bool textComplete = false;

        try
        {
            using (await IndexPathLocks.EnterAsync(finalPath, cancellationToken).ConfigureAwait(false))
            using (await AcquirePublicationLockAsync(documentId, cancellationToken).ConfigureAwait(false))
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                await RestorePreviousDirectoryAsync(finalPath, cancellationToken).ConfigureAwait(false);
            }

            DeleteDirectory(stagingPath);
            Directory.CreateDirectory(stagingPath);
            var (fragmentCount, textBytes, textChars) =
                await WriteIndexAsync(document, fragments, stagingPath, progress, stopwatch,
                    (bytes, complete) => (observedTextBytes, textComplete) = (bytes, complete),
                    cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(stagingPath, GenerationFile), Guid.NewGuid().ToString("N"),
                cancellationToken).ConfigureAwait(false);
            long indexSize = GetIndexSize(stagingPath);

            using var pathLock = await IndexPathLocks.EnterAsync(finalPath, cancellationToken).ConfigureAwait(false);
            using var publicationLock = await AcquirePublicationLockAsync(documentId, cancellationToken).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (!SourceMatches(document))
            {
                throw new DocumentProcessingException(DocumentErrorCode.FileChangedDuringIndexing,
                    $"The source file changed during indexing: '{document.FilePath}'.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            await PublishDirectoryAsync(stagingPath, finalPath, cancellationToken).ConfigureAwait(false);

            return new IndexStats(fragmentCount, textBytes, indexSize, stopwatch.Elapsed, textChars);
        }
        catch (IOException exception) when (IsDiskFull(exception))
        {
            // Until the text stream ends, the source size serves as a fallback for unread text.
            long estimatedTextBytes = textComplete ? observedTextBytes : Math.Max(observedTextBytes, document.SizeBytes);
            long requiredBytes = Math.Min(estimatedTextBytes, long.MaxValue / 3) * 3;
            throw new DocumentProcessingException(DocumentErrorCode.InsufficientDiskSpace,
                $"There is insufficient disk space to build the index for '{document.FileName}'. " +
                $"Estimated required space: {requiredBytes} bytes.", exception, requiredBytes);
        }
        finally
        {
            TryCleanup(() => DeleteDirectory(stagingPath));
        }
    }

    private async Task<(int Count, long TextBytes, long TextChars)> WriteIndexAsync(
        DocumentRecord document, IAsyncEnumerable<Fragment> fragments, string stagingPath,
        IProgress<IndexingProgress>? progress, Stopwatch stopwatch, Action<long, bool> recordTextBytes,
        CancellationToken cancellationToken)
    {
        using var analyzer = new SearchAnalyzer();
        using var directory = FSDirectory.Open(new DirectoryInfo(stagingPath));
        var config = new IndexWriterConfig(LuceneVersion.LUCENE_48, analyzer)
        {
            OpenMode = OpenMode.CREATE,
            Similarity = new BM25Similarity(1.2f, 0.75f)
        };
        if (WriterInfoStream is not null)
        {
            config.SetInfoStream(WriterInfoStream);
        }

        var writer = new IndexWriter(directory, config);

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

                textBytes += Encoding.UTF8.GetByteCount(fragment.Text);
                recordTextBytes(textBytes, false);
                writer.AddDocument(FragmentFields.Encode(fragment));
                count++;
                textChars = Math.Max(textChars, fragment.Location.CharEnd);
                progress?.Report(new IndexingProgress(IndexingStage.Indexing, count, null));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (count == 0)
            {
                throw new DocumentProcessingException(DocumentErrorCode.EmptyDocument, "The source contains no text to index.");
            }

            recordTextBytes(textBytes, true);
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
            cancellationToken.ThrowIfCancellationRequested();
            writer.Dispose();
        }
        catch
        {
            TryCleanup(writer.Rollback);
            TryCleanup(writer.Dispose);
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

    private async Task PublishDirectoryAsync(string stagingPath, string finalPath, CancellationToken cancellationToken)
    {
        CloseReader(finalPath);
        string previousPath = finalPath + PreviousSuffix;
        if (Directory.Exists(finalPath))
        {
            await MoveDirectoryAsync(finalPath, previousPath, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await MoveDirectoryAsync(stagingPath, finalPath, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await RestorePreviousDirectoryAsync(finalPath, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Trace.TraceWarning("Index restoration failed: {0}", exception.Message);
            }

            throw;
        }

        // Startup recovery retries backup cleanup if deletion fails after publication.
        TryCleanup(() => DeleteDirectory(previousPath));
    }

    private async Task RestorePreviousDirectoryAsync(string finalPath, CancellationToken cancellationToken)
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
                await MoveDirectoryAsync(previousPath, finalPath, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task MoveDirectoryAsync(string source, string destination, CancellationToken cancellationToken)
    {
        const int attempts = 10;
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                MoveDirectory(source, destination);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (exception is IOException io && IsDiskFull(io))
                {
                    throw;
                }

                if (attempt == attempts || !IsRetryableMoveError(exception))
                {
                    throw new DocumentProcessingException(DocumentErrorCode.IndexStorageFailed,
                        $"Could not move the index from '{source}' to '{destination}': {exception.Message}", exception);
                }

                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsRetryableMoveError(Exception exception) =>
        exception is UnauthorizedAccessException ||
        (exception.HResult & 0xffff) is 5 or 13 or 32 or 33;

    private static void TryCleanup(Action cleanup)
    {
        try
        {
            cleanup();
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("Index cleanup failed: {0}", exception.Message);
        }
    }

    private static bool IsDiskFull(IOException exception)
    {
        int error = exception.HResult & 0xffff;
        return OperatingSystem.IsWindows() ? error is 39 or 112 : error == 28;
    }
}
