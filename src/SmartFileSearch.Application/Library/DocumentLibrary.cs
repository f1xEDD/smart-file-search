using System.Buffers;
using System.Collections.Immutable;
using System.Security.Cryptography;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Infrastructure.Storage;
using SmartFileSearch.Search.Indexing;

namespace SmartFileSearch.Application.Library;

/// <summary>Coordinates the source fingerprints, registry, and persisted document indexes.</summary>
public sealed class DocumentLibrary(
    SqliteDocumentRegistry registry, IDocumentFormatDetector formatDetector,
    IIndexVersionProvider versions, LuceneDocumentIndex indexes) : IDocumentLibrary
{
    private const int HeaderLength = 8 * 1024;
    private const int HashBufferLength = 64 * 1024;
    private volatile bool _registryReady;

    public Task<DocumentRecord> OpenAsync(
        string path, IProgress<IndexingProgress>? progress, CancellationToken cancellationToken)
    {
        string fullPath = Path.GetFullPath(path);
        return Task.Run(() => OpenCoreAsync(fullPath, progress, cancellationToken), cancellationToken);
    }

    public async Task<DocumentRecord?> GetAsync(Guid documentId, CancellationToken cancellationToken)
    {
        await RestoreRegistryIfNeededAsync(cancellationToken).ConfigureAwait(false);
        while (await registry.GetAsync(documentId, cancellationToken).ConfigureAwait(false) is { } record)
        {
            DocumentRecord checkedRecord = await VerifyIndexAsync(record, cancellationToken).ConfigureAwait(false);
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
            DocumentRecord checkedRecord = await VerifyIndexAsync(record, cancellationToken).ConfigureAwait(false);
            if (checkedRecord == record ||
                await registry.TrySaveAsync(checkedRecord, record, cancellationToken).ConfigureAwait(false))
            {
                result.Add(checkedRecord);
            }
            else if (await GetAsync(record.DocumentId, cancellationToken).ConfigureAwait(false) is { } latest)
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
        await RestoreRegistryIfNeededAsync(cancellationToken).ConfigureAwait(false);
        await indexes.DeleteAsync(documentId, () => registry.DeleteAsync(documentId, CancellationToken.None), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RecoverInterruptedBuildsAsync(CancellationToken cancellationToken)
    {
        await RestoreRegistryIfNeededAsync(cancellationToken).ConfigureAwait(false);
        var records = await registry.ListAsync(cancellationToken).ConfigureAwait(false);
        var documentIds = records.Select(record => record.DocumentId).Concat(indexes.EnumerateIndexIds()).Distinct().Order();
        foreach (Guid documentId in documentIds)
        {
            bool recovered = await indexes.TryRecoverAsync(documentId, async token =>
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
            if (recovered)
            {
                await GetAsync(documentId, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Rechecks the source after indexing and marks its record stale if it changed.</summary>
    public async Task<bool> ValidateBuildSourceAsync(DocumentRecord document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        if (LuceneDocumentIndex.SourceMatches(document))
        {
            return true;
        }

        while (await registry.GetAsync(document.DocumentId, cancellationToken).ConfigureAwait(false) is { } current &&
               current.ContentSha256 == document.ContentSha256 && current.IndexedAtUtc == document.IndexedAtUtc)
        {
            if (await registry.TrySaveAsync(current with { IndexState = IndexState.Stale }, current, cancellationToken)
                .ConfigureAwait(false))
            {
                break;
            }
        }

        return false;
    }

    private async Task<DocumentRecord> OpenCoreAsync(
        string path, IProgress<IndexingProgress>? progress, CancellationToken cancellationToken)
    {
        await RestoreRegistryIfNeededAsync(cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var stamp = ReadStamp(path);
            var known = await registry.FindByPathAsync(path, cancellationToken).ConfigureAwait(false);
            DocumentRecord? previous = known;
            DocumentRecord candidate;
            if (known is not null && stamp.Size == known.SizeBytes && stamp.LastWriteUtc == known.LastWriteUtc)
            {
                candidate = known;
            }
            else
            {
                var (hash, header) = await ReadFingerprintAsync(path, stamp, progress, cancellationToken).ConfigureAwait(false);
                previous ??= await registry.FindByHashAsync(hash, cancellationToken).ConfigureAwait(false);
                if (previous is not null && previous.ContentSha256 == hash)
                {
                    candidate = previous with
                    {
                        FilePath = path, FileName = Path.GetFileName(path), SizeBytes = stamp.Size,
                        LastWriteUtc = stamp.LastWriteUtc
                    };
                }
                else
                {
                    var format = formatDetector.Detect(path, header) ??
                        throw new DocumentProcessingException(DocumentErrorCode.UnsupportedFormat,
                            $"The file format is not supported: '{path}'.");
                    candidate = previous is null
                        ? new DocumentRecord(Guid.NewGuid(), path, Path.GetFileName(path), stamp.Size, stamp.LastWriteUtc,
                            hash, format, new DocumentMetadata(), IndexState.None, 0, 0, null, null)
                        : previous with
                        {
                            SizeBytes = stamp.Size, LastWriteUtc = stamp.LastWriteUtc, ContentSha256 = hash,
                            FilePath = path, FileName = Path.GetFileName(path), Format = format, IndexState = IndexState.Stale
                        };
                }
            }

            candidate = await VerifyIndexAsync(candidate, cancellationToken).ConfigureAwait(false);
            if (candidate == previous)
            {
                return candidate;
            }

            if (ReadStamp(path) != stamp)
            {
                throw SourceChanged(path);
            }

            if (await registry.TrySaveAsync(candidate, previous, cancellationToken).ConfigureAwait(false))
            {
                return candidate;
            }
        }
    }

    private async Task<DocumentRecord> VerifyIndexAsync(DocumentRecord record, CancellationToken cancellationToken)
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
            DocumentRecord published = await indexes.GetPublishedDocumentAsync(record.DocumentId, cancellationToken)
                .ConfigureAwait(false);
            if (published.ContentSha256 == record.ContentSha256 &&
                published.IndexSchemaVersion == record.IndexSchemaVersion && published.AnalyzerVersion == record.AnalyzerVersion)
            {
                return record;
            }
        }
        catch (DocumentProcessingException exception) when (exception.Code == DocumentErrorCode.CorruptedIndex)
        {
            // An unreadable index needs the same rebuild as a missing or incompatible one.
        }

        return record with { IndexState = IndexState.Stale };
    }

    private async Task RestoreRegistryIfNeededAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_registryReady)
        {
            return;
        }

        if (!await registry.NeedsIndexRecoveryAsync(cancellationToken).ConfigureAwait(false))
        {
            _registryReady = true;
            return;
        }

        foreach (Guid documentId in indexes.EnumerateIndexIds().Distinct().Order())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await indexes.TryRecoverAsync(documentId, static _ => Task.FromResult(false), cancellationToken)
                    .ConfigureAwait(false);
                DocumentRecord published = await indexes.GetPublishedDocumentAsync(documentId, cancellationToken)
                    .ConfigureAwait(false);
                var record = await VerifyIndexAsync(published, cancellationToken).ConfigureAwait(false);
                await registry.TrySaveAsync(record, null, cancellationToken).ConfigureAwait(false);
            }
            catch (DocumentProcessingException exception) when (exception.Code == DocumentErrorCode.CorruptedIndex)
            {
                // Only successfully published, readable indexes can restore rows.
            }
        }

        await registry.CompleteIndexRecoveryAsync(cancellationToken).ConfigureAwait(false);
        _registryReady = true;
    }

    private static async Task<(string Hash, byte[] Header)> ReadFingerprintAsync(
        string path, SourceStamp stamp, IProgress<IndexingProgress>? progress, CancellationToken cancellationToken)
    {
        var header = new byte[(int)Math.Min(stamp.Size, HeaderLength)];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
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
        if (!file.Exists)
        {
            throw new FileNotFoundException($"The source file was not found: '{path}'.", path);
        }

        return new SourceStamp(file.Length, file.LastWriteTimeUtc);
    }

    private static DocumentProcessingException SourceChanged(string path) =>
        new(DocumentErrorCode.FileChangedDuringIndexing, $"The source file changed while checking its contents: '{path}'.");

    private readonly record struct SourceStamp(long Size, DateTimeOffset LastWriteUtc);
}
