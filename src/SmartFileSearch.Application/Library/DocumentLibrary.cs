using System.Buffers;
using System.Collections.Immutable;
using System.Security.Cryptography;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Infrastructure.Storage;
using SmartFileSearch.Search.Indexing;

using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Application.Library;

/// <summary>Coordinates the source fingerprints, registry, and persisted document indexes.</summary>
public sealed class DocumentLibrary(
    SqliteDocumentRegistry registry, IDocumentFormatDetector formatDetector,
    IIndexVersionProvider versions, LuceneDocumentIndex indexes, SemanticIndex? semanticIndex = null, TimeProvider? clock = null) : IDocumentLibrary
{
    private const int HeaderLength = 8 * 1024;
    private const int HashBufferLength = 64 * 1024;
    private volatile bool _registryReady;

    public static bool SourceExists(string path) => TryGetExistingSourcePath(path) is not null;

    public static string? TryGetExistingSourcePath(string path) => LocalPath.TryGetExistingFile(path);

    public Task<DocumentRecord> OpenAsync(
        string path, IProgress<IndexingProgress>? progress, CancellationToken cancellationToken)
    {
        string fullPath = Path.GetFullPath(path);
        return Task.Run(async () =>
        {
            string localPath = ResolveSourcePath(fullPath);
            return (await OpenCoreAsync(fullPath, localPath, progress, null, cancellationToken).ConfigureAwait(false)).Document;
        }, cancellationToken);
    }

    internal Task<OpenedDocument> OpenForIndexingAsync(string fullPath, string localPath, IProgress<IndexingProgress> progress,
        Func<Guid, bool> hasActiveBuild, CancellationToken cancellationToken) =>
        OpenCoreAsync(fullPath, localPath, progress, hasActiveBuild, cancellationToken);

    public async Task<DocumentRecord?> GetAsync(Guid documentId, CancellationToken cancellationToken)
    {
        await RestoreRegistryIfNeededAsync(cancellationToken).ConfigureAwait(false);
        return await GetVerifiedRecordAsync(documentId, commitOnly: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DocumentRecord?> GetVerifiedRecordAsync(
        Guid documentId, bool commitOnly, CancellationToken cancellationToken)
    {
        while (await registry.GetAsync(documentId, cancellationToken).ConfigureAwait(false) is { } record)
        {
            DocumentRecord checkedRecord = await VerifyIndexAsync(record, commitOnly, cancellationToken).ConfigureAwait(false);
            if (checkedRecord == record ||
                await registry.TrySaveAsync(checkedRecord, record, cancellationToken).ConfigureAwait(false))
            {
                return checkedRecord;
            }
        }

        return null;
    }

    public async Task<ImmutableArray<DocumentRecord>> ListAsync(CancellationToken cancellationToken)
    {
        await RestoreRegistryIfNeededAsync(cancellationToken).ConfigureAwait(false);
        var records = await registry.ListAsync(cancellationToken).ConfigureAwait(false);
        var result = ImmutableArray.CreateBuilder<DocumentRecord>(records.Length);
        foreach (DocumentRecord record in records)
        {
            DocumentRecord checkedRecord = await VerifyIndexAsync(record, commitOnly: true, cancellationToken).ConfigureAwait(false);
            if (checkedRecord == record ||
                await registry.TrySaveAsync(checkedRecord, record, cancellationToken).ConfigureAwait(false))
            {
                result.Add(checkedRecord);
            }
            else if (await GetVerifiedRecordAsync(record.DocumentId, commitOnly: true, cancellationToken)
                         .ConfigureAwait(false) is { } latest)
            {
                result.Add(latest);
            }
        }

        return result.ToImmutable();
    }

    public async Task UpdateAsync(DocumentRecord document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        await RestoreRegistryIfNeededAsync(cancellationToken).ConfigureAwait(false);
        string fullPath = Path.GetFullPath(document.FilePath);
        document = document with { FilePath = fullPath, FileName = Path.GetFileName(fullPath) };
        while (true)
        {
            var current = await registry.GetAsync(document.DocumentId, cancellationToken).ConfigureAwait(false);
            if (await registry.TrySaveAsync(document, current, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var owner = await registry.FindByPathAsync(fullPath, cancellationToken).ConfigureAwait(false);
            if (owner is not null && owner.DocumentId != document.DocumentId)
            {
                throw new InvalidOperationException($"The path '{fullPath}' belongs to another document.");
            }
        }
    }

    public async Task DeleteAsync(Guid documentId, CancellationToken cancellationToken)
    {
        if (semanticIndex is not null)
        {
            await semanticIndex.StopAsync(documentId, cancellationToken).ConfigureAwait(false);
        }

        await RestoreRegistryIfNeededAsync(cancellationToken).ConfigureAwait(false);
        var document = await registry.GetAsync(documentId, cancellationToken).ConfigureAwait(false);
        await DocumentIndexingService.DeleteAfterBuildAsync(indexes.IndexesDirectory, documentId, document?.FilePath,
            token => indexes.DeleteAsync(documentId, () => registry.DeleteAsync(documentId, CancellationToken.None), token),
            cancellationToken).ConfigureAwait(false);
        SemanticIndex.DeleteCheckpoint(SemanticIndex.CheckpointPath(indexes.IndexesDirectory, documentId));
    }

    public async Task RecoverInterruptedBuildsAsync(CancellationToken cancellationToken)
    {
        if (!await RestoreRegistryIfNeededAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var records = await registry.ListAsync(cancellationToken).ConfigureAwait(false);
        if (Directory.Exists(indexes.IndexesDirectory))
        {
            // Only our two-GUID temporary names. A grace period protects other publishers.
            foreach (string path in Directory.EnumerateFiles(indexes.IndexesDirectory, ".vectors-*.tmp"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parts = Path.GetFileNameWithoutExtension(path).Split('-');
                if (parts.Length == 3 && Guid.TryParseExact(parts[1], "N", out _) &&
                    Guid.TryParseExact(parts[2], "N", out _))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(path) < (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime.AddHours(-1))
                        {
                            File.Delete(path);
                        }
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        System.Diagnostics.Trace.TraceWarning("Stale vector cleanup failed ({0}).", exception.GetType().Name);
                    }
                }
            }
        }

        var stagedIds = Directory.Exists(indexes.IndexesDirectory)
            ? Directory.EnumerateDirectories(indexes.IndexesDirectory, "*.building")
                .Select(path => Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out Guid id) ? (Guid?)id : null)
                .OfType<Guid>()
            : [];
        var documentIds = records.Where(record => record.IndexState == IndexState.Building)
            .Select(record => record.DocumentId).Concat(stagedIds).Distinct().Order();
        foreach (Guid documentId in documentIds)
        {
            await indexes.TryRecoverAsync(documentId, async token =>
            {
                while (await registry.GetAsync(documentId, token).ConfigureAwait(false) is { } record)
                {
                    if (record.IndexState != IndexState.Building ||
                        await registry.TrySaveAsync(record with { IndexState = IndexState.Failed }, record, token).ConfigureAwait(false))
                    {
                        return false;
                    }
                }

                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Rechecks the source fingerprint captured at the start of this build.</summary>
    /// <param name="document">T11 passes the source record used for BuildAsync, before or after saving Ready.
    /// A Ready record produced by that build can also be used if it carries the original source fingerprint.</param>
    /// <param name="cancellationToken">Cancels the registry update.</param>
    public Task<bool> ValidateBuildSourceAsync(DocumentRecord document, CancellationToken cancellationToken) =>
        ValidateBuildSourceAsync(document, null, cancellationToken);

    internal async Task<bool> ValidateBuildSourceAsync(DocumentRecord document, string? expectedPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        if (LocalPath.TryGetExistingFile(document.FilePath) is { } localPath &&
            (expectedPath is null || localPath.Equals(expectedPath, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) &&
            LuceneDocumentIndex.SourceMatches(document, localPath))
        {
            return true;
        }

        while (await registry.GetAsync(document.DocumentId, cancellationToken).ConfigureAwait(false) is { } current &&
               current.ContentSha256 == document.ContentSha256 &&
               current.SizeBytes == document.SizeBytes && current.LastWriteUtc == document.LastWriteUtc &&
               current.FilePath.Equals(document.FilePath, OperatingSystem.IsWindows()
                   ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            if (current.IndexState == IndexState.Stale ||
                await registry.TrySaveAsync(current with { IndexState = IndexState.Stale }, current, cancellationToken)
                    .ConfigureAwait(false))
            {
                break;
            }
        }

        return false;
    }

    private async Task<OpenedDocument> OpenCoreAsync(string path, string localPath, IProgress<IndexingProgress>? progress,
        Func<Guid, bool>? hasActiveBuild, CancellationToken cancellationToken)
    {
        await RestoreRegistryIfNeededAsync(cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var stamp = ReadSourceStamp(localPath);
            var known = await registry.FindByPathAsync(path, cancellationToken).ConfigureAwait(false);
            DocumentRecord? previous = known;
            DocumentRecord candidate;
            if (known is { ContentSha256.Length: > 0 } &&
                stamp.Size == known.SizeBytes && stamp.LastWriteUtc == known.LastWriteUtc)
            {
                candidate = known;
            }
            else
            {
                var (hash, header) = await ReadSourceFingerprintAsync(localPath, stamp, progress, cancellationToken).ConfigureAwait(false);
                previous ??= await FindMovedDocumentAsync(hash, cancellationToken).ConfigureAwait(false);
                if (previous is not null && previous.ContentSha256 == hash &&
                    Path.GetExtension(previous.FilePath).Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase))
                {
                    candidate = previous with
                    {
                        FilePath = path, FileName = Path.GetFileName(path), SizeBytes = stamp.Size,
                        LastWriteUtc = stamp.LastWriteUtc
                    };
                }
                else
                {
                    var format = DetectSourceFormat(path, localPath, header) ??
                        throw new DocumentProcessingException(DocumentErrorCode.UnsupportedFormat,
                            $"The file format is not supported: '{path}'.");
                    candidate = previous is null
                        ? new DocumentRecord(Guid.NewGuid(), path, Path.GetFileName(path), stamp.Size, stamp.LastWriteUtc,
                            hash, format, new DocumentMetadata(), IndexState.None, 0, 0, null, null)
                        : previous with
                        {
                            SizeBytes = stamp.Size, LastWriteUtc = stamp.LastWriteUtc, ContentSha256 = hash,
                            FilePath = path, FileName = Path.GetFileName(path), Format = format,
                            Metadata = format == previous.Format ? previous.Metadata : new DocumentMetadata(),
                            IndexState = previous.IndexState == IndexState.Ready &&
                                (previous.ContentSha256 != hash || previous.Format != format)
                                ? IndexState.Stale : previous.IndexState
                        };
                }
            }

            if (previous is not null && hasActiveBuild?.Invoke(previous.DocumentId) == true)
            {
                return new OpenedDocument(previous, SkippedVerification: true);
            }

            candidate = await VerifyIndexAsync(candidate, commitOnly: false, cancellationToken).ConfigureAwait(false);
            if (candidate == previous)
            {
                return new OpenedDocument(candidate);
            }

            if (ReadSourceStamp(localPath) != stamp)
            {
                throw SourceChanged(path);
            }

            if (await registry.TrySaveAsync(candidate, previous, cancellationToken).ConfigureAwait(false))
            {
                return new OpenedDocument(candidate);
            }
        }
    }

    internal async Task<DocumentRecord?> RecordCancelledOpenAsync(string path, string localPath, CancellationToken cancellationToken)
    {
        var current = await registry.FindByPathAsync(path, cancellationToken).ConfigureAwait(false);
        if (current?.IndexState is IndexState.Ready or IndexState.Stale or IndexState.Building or IndexState.Cancelled)
        {
            return current;
        }

        DocumentRecord cancelled;
        if (current is not null)
        {
            cancelled = current with { IndexState = IndexState.Cancelled };
        }
        else
        {
            try
            {
                var stamp = ReadStamp(localPath);
                var header = new byte[(int)Math.Min(stamp.Size, HeaderLength)];
                await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
                if (DetectSourceFormat(path, localPath, header) is not { } format)
                {
                    return null;
                }

                // An interrupted first open has no digest. A retry always fingerprints this record.
                cancelled = new DocumentRecord(Guid.NewGuid(), path, Path.GetFileName(path), stamp.Size, stamp.LastWriteUtc,
                    "", format, new DocumentMetadata(), IndexState.Cancelled, 0, 0, null, null);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                DocumentProcessingException { Code: DocumentErrorCode.SourceUnavailable })
            {
                return null;
            }
        }

        return await registry.TrySaveAsync(cancelled, current, cancellationToken).ConfigureAwait(false)
            ? cancelled
            : await registry.FindByPathAsync(path, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DocumentRecord?> FindMovedDocumentAsync(string hash, CancellationToken cancellationToken)
    {
        foreach (DocumentRecord matching in await registry.FindByHashAsync(hash, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                string localPath = LocalPath.Resolve(matching.FilePath);
                var stamp = ReadStamp(localPath);
                var (existingHash, _) = await ReadFingerprintAsync(localPath, stamp, null, cancellationToken)
                    .ConfigureAwait(false);
                if (existingHash != hash)
                {
                    return matching;
                }
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return matching;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException ||
                exception is DocumentProcessingException { Code: DocumentErrorCode.FileChangedDuringIndexing })
            {
                // An unreadable or changing source is not evidence of a move.
            }
        }

        return null;
    }

    private async Task<DocumentRecord> VerifyIndexAsync(
        DocumentRecord record, bool commitOnly, CancellationToken cancellationToken)
    {
        if (record.IndexState != IndexState.Ready)
        {
            return record;
        }

        if (record.IndexSchemaVersion != versions.IndexSchemaVersion || record.AnalyzerVersion != versions.AnalyzerVersion)
        {
            return record with { IndexState = IndexState.Stale };
        }

        try
        {
            var published = await (commitOnly
                ? indexes.ReadPublishedCommitAsync(record.DocumentId, cancellationToken)
                : indexes.GetPublishedDocumentAsync(record.DocumentId, cancellationToken)).ConfigureAwait(false);
            return VerifyIndexMetadata(record, published);
        }
        catch (Exception exception) when (IsCorruptIndex(exception))
        {
            return record with { IndexState = IndexState.Stale };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Keep the last known state. The next read retries access to the index.
            return record;
        }
    }

    internal static bool IsCorruptIndex(Exception exception) =>
        exception is DocumentProcessingException { Code: DocumentErrorCode.CorruptedIndex }
            or FileNotFoundException or DirectoryNotFoundException;

    private static DocumentRecord VerifyIndexMetadata(DocumentRecord record, DocumentRecord published) =>
        published.ContentSha256 == record.ContentSha256 && published.Format == record.Format &&
        published.IndexSchemaVersion == record.IndexSchemaVersion && published.AnalyzerVersion == record.AnalyzerVersion
            ? record
            : record with { IndexState = IndexState.Stale };

    private async Task<bool> RestoreRegistryIfNeededAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_registryReady)
        {
            return true;
        }

        if (!await registry.NeedsIndexRecoveryAsync(cancellationToken).ConfigureAwait(false))
        {
            _registryReady = true;
            return true;
        }

        bool recoveryComplete = true;
        foreach (Guid documentId in indexes.EnumerateIndexIds().Distinct().Order())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await indexes.TryRecoverPublishedCommitAsync(documentId, (published, token) =>
            {
                var record = published.IndexSchemaVersion == versions.IndexSchemaVersion &&
                    published.AnalyzerVersion == versions.AnalyzerVersion
                        ? published
                        : published with { IndexState = IndexState.Stale };
                return registry.RestoreAsync(record, token);
            }, cancellationToken).ConfigureAwait(false))
            {
                recoveryComplete = false;
            }
        }

        if (recoveryComplete)
        {
            await registry.CompleteIndexRecoveryAsync(cancellationToken).ConfigureAwait(false);
            _registryReady = true;
        }

        return recoveryComplete;
    }

    private static async Task<(string Hash, byte[] Header)> ReadFingerprintAsync(
        string path, SourceStamp stamp, IProgress<IndexingProgress>? progress, CancellationToken cancellationToken)
    {
        var header = new byte[(int)Math.Min(stamp.Size, HeaderLength)];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            throw SourceChanged(path);
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header);
        long processed = header.Length;
        progress?.Report(new IndexingProgress(IndexingStage.Hashing, processed, stamp.Size));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(HashBufferLength);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, HashBufferLength), cancellationToken)
                       .ConfigureAwait(false)) != 0)
            {
                processed += read;
                hash.AppendData(buffer, 0, read);
                progress?.Report(new IndexingProgress(IndexingStage.Hashing, processed, stamp.Size));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (processed != stamp.Size || ReadStamp(path) != stamp)
            {
                throw SourceChanged(path);
            }

            return (Convert.ToHexString(hash.GetHashAndReset()), header);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static SourceStamp ReadStamp(string path)
    {
        var file = new FileInfo(path);
        return new SourceStamp(file.Length, file.LastWriteTimeUtc);
    }

    private static SourceStamp ReadSourceStamp(string path)
    {
        try
        {
            return ReadStamp(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw SourceUnavailable(path, exception);
        }
    }

    private static async Task<(string Hash, byte[] Header)> ReadSourceFingerprintAsync(string path, SourceStamp stamp,
        IProgress<IndexingProgress>? progress, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadFingerprintAsync(path, stamp, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw SourceUnavailable(path, exception);
        }
    }

    private FileFormat? DetectSourceFormat(string path, string localPath, byte[] header)
    {
        try
        {
            return formatDetector.Detect(path, localPath, header);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw SourceUnavailable(path, exception);
        }
    }

    internal static DocumentProcessingException SourceUnavailable(string path, Exception exception) =>
        new(DocumentErrorCode.SourceUnavailable, $"Could not read the source '{path}'.", exception);

    internal static string ResolveSourcePath(string path)
    {
        try { return LocalPath.Resolve(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw SourceUnavailable(path, exception);
        }
    }

    private static DocumentProcessingException SourceChanged(string path) =>
        new(DocumentErrorCode.FileChangedDuringIndexing, $"The source file changed while checking its contents: '{path}'.");

    private readonly record struct SourceStamp(long Size, DateTimeOffset LastWriteUtc);

    internal sealed record OpenedDocument(DocumentRecord Document, bool SkippedVerification = false);
}
