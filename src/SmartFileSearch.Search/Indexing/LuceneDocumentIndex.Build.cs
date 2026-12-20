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
    internal Func<DirectoryInfo, FSDirectory> OpenWriteDirectory { get; init; } = FSDirectory.Open;

    public Task<IndexStats> BuildAsync(
        DocumentRecord document, IAsyncEnumerable<Fragment> fragments, IProgress<IndexingProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        return BuildAsync(document, document.FilePath, fragments, progress, cancellationToken);
    }

    public Task<IndexStats> BuildAsync(
        DocumentRecord document, string localPath, IAsyncEnumerable<Fragment> fragments, IProgress<IndexingProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(fragments);
        return Task.Run(() => BuildCoreAsync(document, localPath, fragments, progress, cancellationToken), cancellationToken);
    }

    private async Task<IndexStats> BuildCoreAsync(
        DocumentRecord document, string localPath, IAsyncEnumerable<Fragment> fragments, IProgress<IndexingProgress>? progress,
        CancellationToken cancellationToken)
    {
        Guid documentId = document.DocumentId;
        cancellationToken.ThrowIfCancellationRequested();
        string finalPath = GetIndexPath(documentId);
        string stagingPath = finalPath + BuildingSuffix;
        var stopwatch = Stopwatch.StartNew();
        FileStream? writerLock = null;

        try
        {
            writerLock = AcquireWriterLock(documentId);
            using (await IndexPathLocks.EnterAsync(finalPath, cancellationToken).ConfigureAwait(false))
            using (await AcquirePublicationLockAsync(documentId, cancellationToken).ConfigureAwait(false))
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                RejectLink(new DirectoryInfo(finalPath));
                RejectLink(new DirectoryInfo(finalPath + PreviousSuffix));
                await RestorePreviousDirectoryAsync(finalPath, cancellationToken).ConfigureAwait(false);
            }

            DeleteDirectory(stagingPath);
            Directory.CreateDirectory(stagingPath);
            var stats = await WriteIndexAsync(document, fragments, stagingPath, progress, stopwatch, cancellationToken)
                .ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(stagingPath, GenerationFile), Guid.NewGuid().ToString("N"),
                cancellationToken).ConfigureAwait(false);
            long indexSize = GetIndexSize(stagingPath);

            using var pathLock = await IndexPathLocks.EnterAsync(finalPath, cancellationToken).ConfigureAwait(false);
            using var publicationLock = await AcquirePublicationLockAsync(documentId, cancellationToken).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (!SourceMatches(document, localPath))
            {
                throw new DocumentProcessingException(DocumentErrorCode.FileChangedDuringIndexing,
                    $"The source file changed during indexing: '{document.FilePath}'.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            await PublishDirectoryAsync(stagingPath, finalPath, cancellationToken).ConfigureAwait(false);

            return stats with { IndexSizeBytes = indexSize };
        }
        catch (Exception exception) when (exception is not DocumentProcessingException && IsDiskFull(exception))
        {
            throw new DocumentProcessingException(DocumentErrorCode.InsufficientDiskSpace,
                $"There is insufficient disk space to build the index for '{document.FileName}'.", exception);
        }
        finally
        {
            if (writerLock is not null)
            {
                using (writerLock)
                {
                    TryCleanup(() => DeleteDirectory(stagingPath));
                }
            }
        }
    }

    private async Task<IndexStats> WriteIndexAsync(
        DocumentRecord document, IAsyncEnumerable<Fragment> fragments, string stagingPath,
        IProgress<IndexingProgress>? progress, Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        using var analyzer = new SearchAnalyzer();
        using var directory = OpenWriteDirectory(new DirectoryInfo(stagingPath));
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

            progress?.Report(new IndexingProgress(IndexingStage.Committing, 0, null));
            cancellationToken.ThrowIfCancellationRequested();
            var stats = new IndexStats(count, textBytes, 0, stopwatch.Elapsed, textChars);
            var published = document with
            {
                IndexState = IndexState.Ready,
                IndexedAtUtc = DateTimeOffset.UtcNow,
                IndexSchemaVersion = FragmentFields.SchemaVersion,
                AnalyzerVersion = SearchFields.AnalyzerVersion,
                Stats = stats
            };
            writer.SetCommitData(new Dictionary<string, string> { [RecordCommitKey] = JsonSerializer.Serialize(published) });
            writer.Commit();
            cancellationToken.ThrowIfCancellationRequested();
            writer.Dispose();
            return stats;
        }
        catch
        {
            TryCleanup(writer.Rollback);
            TryCleanup(writer.Dispose);
            throw;
        }
    }

    /// <summary>Checks the original source fingerprint captured before indexing.</summary>
    public static bool SourceMatches(DocumentRecord document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return SourceMatches(document, document.FilePath);
    }

    public static bool SourceMatches(DocumentRecord document, string localPath)
    {
        ArgumentNullException.ThrowIfNull(document);
        var source = new FileInfo(localPath);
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
                Trace.TraceWarning("Index restoration failed: {0}", exception.GetType().Name);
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
            Trace.TraceWarning("Index cleanup failed: {0}", exception.GetType().Name);
        }
    }

    internal static bool IsDiskFull(Exception exception)
    {
        for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
        {
            if (cause is IOException && (cause.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027)
                    or unchecked((int)0x80070718) ||
                (OperatingSystem.IsWindows() ? cause.HResult is 39 or 112 or 1816 : cause.HResult == 28) ||
                (OperatingSystem.IsLinux() && cause.HResult == 122) || (OperatingSystem.IsMacOS() && cause.HResult == 69)))
            {
                return true;
            }
        }

        return false;
    }
}
