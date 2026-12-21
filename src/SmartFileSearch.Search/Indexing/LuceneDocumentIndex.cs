using System.Collections.Immutable;
using System.Text.Json;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Store;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using Directory = System.IO.Directory;
using LuceneQuery = Lucene.Net.Search.Query;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("SmartFileSearch.UnitTests")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("SmartFileSearch.IntegrationTests")]

namespace SmartFileSearch.Search.Indexing;

/// <summary>Owns the readers and writers for document indexes under one storage root.</summary>
public sealed partial class LuceneDocumentIndex(string indexesDirectory)
    : IDocumentIndexWriter, IDocumentIndexReader, IDisposable
{
    private const string GenerationFile = "generation";
    private const string RecordCommitKey = "document_record";
    private const string BuildingSuffix = ".building";
    private const string PreviousSuffix = ".previous";
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private volatile bool _disposed;

    public string IndexesDirectory { get; } = Path.GetFullPath(indexesDirectory);

    public Task<Fragment?> GetFragmentAsync(Guid documentId, int fragmentId, CancellationToken cancellationToken) =>
        Task.Run(() => WithSnapshotAsync<Fragment?>(documentId, snapshot =>
        {
            var query = new TermQuery(new Term(FragmentFields.FragmentId, FragmentFields.FormatId(fragmentId)));
            var hits = snapshot.Searcher.Search(query, 1).ScoreDocs;
            return hits.Length == 0 ? null : GetFragment(snapshot, documentId, hits[0].Doc);
        }, cancellationToken), cancellationToken);

    public Task<(Guid Generation, int FragmentCount)> GetFragmentGenerationAsync(Guid documentId,
        CancellationToken cancellationToken) =>
        WithSnapshotAsync(documentId, snapshot => (Guid.ParseExact(snapshot.Generation, "N"), snapshot.Reader.NumDocs),
            cancellationToken);

    public Task<Fragment[]?> ReadFragmentsAsync(Guid documentId, Guid generation, IReadOnlyList<int> ordinals,
        CancellationToken cancellationToken) => WithSnapshotAsync<Fragment[]?>(documentId, snapshot =>
    {
        if (Guid.ParseExact(snapshot.Generation, "N") != generation)
        {
            return null;
        }

        var fragments = new Fragment[ordinals.Count];
        for (int i = 0; i < ordinals.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int ordinal = ordinals[i];
            var query = new TermQuery(new Term(FragmentFields.FragmentId, FragmentFields.FormatId(ordinal)));
            var hits = snapshot.Searcher.Search(query, 1).ScoreDocs;
            if (hits.Length == 0)
            {
                return null;
            }

            fragments[i] = GetFragment(snapshot, documentId, hits[0].Doc);
        }

        return fragments;
    }, cancellationToken);

    public async Task<bool> PublishVectorFileAsync(Guid documentId, Guid generation, string temporaryPath,
        CancellationToken cancellationToken)
    {
        string path = GetIndexPath(documentId);
        using var pathLock = await IndexPathLocks.EnterAsync(path, cancellationToken).ConfigureAwait(false);
        using var publicationLock = await AcquirePublicationLockAsync(documentId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (TryReadGeneration(path) != generation.ToString("N"))
        {
            return false;
        }

        File.Move(temporaryPath, GetVectorPath(documentId), overwrite: true);
        return true;
    }

    public string GetVectorPath(Guid documentId) => Path.Combine(GetIndexPath(documentId), "vectors.bin");

    public Task<IndexCandidates> FindCandidatesAsync(
        Guid documentId, ParsedQuery query, SearchMode mode, int maxCandidates, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegative(maxCandidates);
        cancellationToken.ThrowIfCancellationRequested();
        return query.Concepts.IsEmpty
            ? Task.FromResult(new IndexCandidates([], []))
            : Task.Run(() => WithSnapshotAsync(documentId, snapshot => SelectCandidates(snapshot, documentId, query,
                mode, maxCandidates, null, cancellationToken), cancellationToken), cancellationToken);
    }

    internal static IndexCandidates SelectCandidates(IndexSnapshot snapshot, Guid documentId, ParsedQuery query,
        SearchMode mode, int maxCandidates, SearchOptions? options, CancellationToken cancellationToken)
    {
        LuceneQuery luceneQuery = CandidateQuery.Build(query, mode, options, cancellationToken);
        var weights = CandidateQuery.GetIdfWeights(snapshot.Reader, query, mode, options is null, cancellationToken);
        return new IndexCandidates(Find(snapshot, documentId, luceneQuery, maxCandidates, cancellationToken), weights);
    }

    /// <summary>Opens the current index and reads its provenance without consulting the source file.</summary>
    public Task<DocumentRecord> GetPublishedDocumentAsync(Guid documentId, CancellationToken cancellationToken) =>
        WithSnapshotAsync(documentId, snapshot => snapshot.PublishedDocument ??=
            DecodePublishedDocument(documentId, GetReadableIndexPath(GetIndexPath(documentId)), snapshot.Reader.IndexCommit.UserData),
            cancellationToken);

    /// <summary>Reads the published commit without opening a search reader or warming the reader cache.</summary>
    public Task<DocumentRecord> ReadPublishedCommitAsync(Guid documentId, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            string path = GetIndexPath(documentId);
            using var pathLock = await IndexPathLocks.EnterAsync(path, cancellationToken).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var publicationLock = await AcquirePublicationLockAsync(documentId, cancellationToken).ConfigureAwait(false);
            try { return ReadCommit(documentId, GetReadableIndexPath(path)); }
            catch (Exception exception) when (IsIndexReadFailure(exception))
            {
                throw CorruptedIndex(documentId, exception);
            }
        }, cancellationToken);

    private static DocumentRecord ReadCommit(Guid documentId, string path)
    {
        ReadGeneration(path);
        using var directory = FSDirectory.Open(new DirectoryInfo(path));
        var segments = new SegmentInfos();
        segments.Read(directory);
        return DecodePublishedDocument(documentId, path, segments.UserData);
    }

    private static DocumentRecord DecodePublishedDocument(Guid documentId, string path, IDictionary<string, string> data)
    {
        try
        {
            if (!data.TryGetValue(RecordCommitKey, out string? json) ||
                JsonSerializer.Deserialize<DocumentRecord>(json) is not { } record ||
                record.DocumentId != documentId || record.IndexState != IndexState.Ready ||
                record.FilePath is not { Length: > 0 } || record.FilePath.Contains('\0') ||
                !Path.IsPathFullyQualified(record.FilePath) || Path.GetFileName(record.FilePath) != record.FileName ||
                record.ContentSha256 is not { Length: 64 } || !record.ContentSha256.All(Uri.IsHexDigit) ||
                !Enum.IsDefined(record.Format) || record.Metadata is null ||
                record.SizeBytes < 0 || record.LastWriteUtc == default || record.IndexedAtUtc is null ||
                record.IndexSchemaVersion <= 0 || record.AnalyzerVersion <= 0 ||
                record.Stats is not { FragmentCount: > 0, IndexedTextBytes: > 0, ExtractedTextChars: > 0 })
            {
                throw new InvalidDataException("Missing or invalid document metadata in the index commit.");
            }

            return record with { Stats = record.Stats with { IndexSizeBytes = GetIndexSize(path) } };
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Invalid document metadata in the index commit.", exception);
        }
    }

    /// <summary>Removes all index files for the document after closing its cached reader.</summary>
    public Task DeleteAsync(Guid documentId, Func<Task> deleteRecord, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var writerLock = AcquireWriterLock(documentId);
            string path = GetIndexPath(documentId);
            using var pathLock = await IndexPathLocks.EnterAsync(path, cancellationToken).ConfigureAwait(false);
            using var publicationLock = await AcquirePublicationLockAsync(documentId, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            CloseReader(path);
            DeleteDirectory(path + BuildingSuffix);
            DeleteDirectory(path + PreviousSuffix);
            DeleteDirectory(path);

            await deleteRecord().ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>Restores an interrupted replacement or removes its temporary files. Active builds are skipped.</summary>
    public Task<bool> TryRecoverAsync(Guid documentId, Func<CancellationToken, Task<bool>> isOrphan,
        CancellationToken cancellationToken) =>
        TryRecoverAsync(documentId, isOrphan, null, cancellationToken);

    /// <summary>Recovers a published commit after registry loss and removes unreadable indexes.</summary>
    public Task<bool> TryRecoverPublishedCommitAsync(Guid documentId,
        Func<DocumentRecord, CancellationToken, Task> restoreRecord, CancellationToken cancellationToken) =>
        TryRecoverAsync(documentId, static _ => Task.FromResult(false), async (path, token) =>
        {
            string previousPath = path + PreviousSuffix;
            DocumentRecord? record = TryReadCommit(documentId, path);
            if (record is null)
            {
                record = TryReadCommit(documentId, previousPath);
                CloseReader(path);
                DeleteDirectory(path);
                if (record is not null)
                {
                    await MoveDirectoryAsync(previousPath, path, token).ConfigureAwait(false);
                }
            }

            DeleteDirectory(previousPath);
            if (record is not null)
            {
                await restoreRecord(record, token).ConfigureAwait(false);
            }
        }, cancellationToken);

    private static DocumentRecord? TryReadCommit(Guid documentId, string path)
    {
        try { return ReadCommit(documentId, path); }
        catch (Exception exception) when (IsIndexReadFailure(exception) ||
            exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private Task<bool> TryRecoverAsync(Guid documentId, Func<CancellationToken, Task<bool>> isOrphan,
        Func<string, CancellationToken, Task>? recoverCommit, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var writerLock = TryAcquireLock(documentId, "write");
            if (writerLock is null)
            {
                return false;
            }

            string path = GetIndexPath(documentId);
            using var pathLock = await IndexPathLocks.EnterAsync(path, cancellationToken).ConfigureAwait(false);
            using var publicationLock = await AcquirePublicationLockAsync(documentId, cancellationToken).ConfigureAwait(false);
            bool removePublished = await isOrphan(cancellationToken).ConfigureAwait(false);
            if (removePublished)
            {
                CloseReader(path);
                DeleteDirectory(path);
                DeleteDirectory(path + PreviousSuffix);
            }
            else if (recoverCommit is null)
            {
                await RestorePreviousDirectoryAsync(path, cancellationToken).ConfigureAwait(false);
            }

            DeleteDirectory(path + BuildingSuffix);
            if (recoverCommit is not null)
            {
                await recoverCommit(path, cancellationToken).ConfigureAwait(false);
            }
            return true;
        }, cancellationToken);

    /// <summary>Lists document identifiers with a published, staged, or retained index directory.</summary>
    public IEnumerable<Guid> EnumerateIndexIds()
    {
        if (!Directory.Exists(IndexesDirectory))
        {
            yield break;
        }

        foreach (string path in Directory.EnumerateDirectories(IndexesDirectory))
        {
            string name = Path.GetFileName(path);
            string id = name.EndsWith(BuildingSuffix, StringComparison.Ordinal) ||
                        name.EndsWith(PreviousSuffix, StringComparison.Ordinal)
                ? Path.GetFileNameWithoutExtension(name)
                : name;
            if (Guid.TryParseExact(id, "D", out Guid documentId))
            {
                yield return documentId;
            }
        }
    }

    internal Task<int> GetDocFreqAsync(Guid documentId, Term term, CancellationToken cancellationToken) =>
        WithSnapshotAsync(documentId, snapshot => snapshot.Reader.DocFreq(term), cancellationToken);

    internal Task<long> GetTotalTermFreqAsync(Guid documentId, Term term, CancellationToken cancellationToken) =>
        WithSnapshotAsync(documentId, snapshot => snapshot.Reader.TotalTermFreq(term), cancellationToken);

    internal Task<int> GetNumDocsAsync(Guid documentId, CancellationToken cancellationToken) =>
        WithSnapshotAsync(documentId, snapshot => snapshot.Reader.NumDocs, cancellationToken);

    internal Task<ImmutableArray<IndexCandidate>> SearchAsync(
        Guid documentId, LuceneQuery query, int maxCandidates, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxCandidates);
        return WithSnapshotAsync(documentId, snapshot => Find(snapshot, documentId, query, maxCandidates, cancellationToken),
            cancellationToken);
    }

    /// <summary>Runs a batch of reads against one generation. The snapshot is valid only within the callback.</summary>
    /// <remarks>Use the supplied reader and searcher directly. Publication for this path waits for the callback to finish.</remarks>
    internal async Task<T> WithSnapshotAsync<T>(
        Guid documentId, Func<IndexSnapshot, T> read, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        string path = GetIndexPath(documentId);
        using var pathLock = await IndexPathLocks.EnterAsync(path, cancellationToken).ConfigureAwait(false);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        IndexSnapshot? snapshot = null;
        try
        {
            // A missing marker can be the gap between the two publication moves. Recheck under the publication lock.
            snapshot = BorrowReader(path, TryReadGeneration(path));
            if (snapshot is null)
            {
                using var publicationLock = await AcquirePublicationLockAsync(documentId, cancellationToken)
                    .ConfigureAwait(false);
                string readablePath = GetReadableIndexPath(path);
                string generation = ReadGeneration(readablePath);
                snapshot = BorrowReader(path, generation) ?? OpenReader(path, readablePath, generation);
            }

            T result = read(snapshot);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception exception) when (IsIndexReadFailure(exception))
        {
            CloseReader(path);
            throw CorruptedIndex(documentId, exception);
        }
        finally
        {
            snapshot?.Release();
        }
    }

    private static bool IsIndexReadFailure(Exception exception) =>
        exception is CorruptIndexException or IndexFormatTooOldException or IndexFormatTooNewException
            or EndOfStreamException or InvalidDataException;

    private static DocumentProcessingException CorruptedIndex(Guid documentId, Exception exception) =>
        new(DocumentErrorCode.CorruptedIndex,
            $"The index for document {documentId:D} could not be read. Rebuild the index.", exception);

    private static string ReadGeneration(string path)
    {
        string? generation = TryReadGeneration(path);
        if (!Guid.TryParseExact(generation, "N", out _))
        {
            throw new InvalidDataException($"The index directory is missing or its generation marker is invalid: '{path}'.");
        }

        return generation;
    }

    private static string? TryReadGeneration(string path)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(path, GenerationFile), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static Fragment GetFragment(IndexSnapshot snapshot, Guid documentId, int luceneId) =>
        FragmentFields.Decode(documentId, snapshot.Searcher.Doc(luceneId));

    private static ImmutableArray<IndexCandidate> Find(
        IndexSnapshot snapshot, Guid documentId, LuceneQuery query, int maxCandidates, CancellationToken cancellationToken)
    {
        int count = Math.Min(maxCandidates, snapshot.Reader.NumDocs);
        if (count == 0)
        {
            return [];
        }

        var hits = snapshot.Searcher.Search(query, count).ScoreDocs;
        var candidates = ImmutableArray.CreateBuilder<IndexCandidate>(hits.Length);
        foreach (ScoreDoc hit in hits)
        {
            cancellationToken.ThrowIfCancellationRequested();
            candidates.Add(new IndexCandidate(GetFragment(snapshot, documentId, hit.Doc), hit.Score));
        }

        return candidates.MoveToImmutable();
    }

    private string GetIndexPath(Guid documentId) => Path.Combine(IndexesDirectory, documentId.ToString("D"));

    // A failed rollback can leave the last published commit in the backup directory.
    private static string GetReadableIndexPath(string path)
    {
        RejectLink(new DirectoryInfo(path));
        if (Directory.Exists(path))
        {
            return path;
        }

        string previous = path + PreviousSuffix;
        RejectLink(new DirectoryInfo(previous));
        return Directory.Exists(previous) ? previous : path;
    }

    private FileStream AcquireWriterLock(Guid documentId) =>
        TryAcquireLock(documentId, "write") ?? throw new DocumentProcessingException(DocumentErrorCode.IndexLocked,
            $"Document {documentId:D} is already being indexed.");

    private async Task<FileStream> AcquirePublicationLockAsync(
        Guid documentId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FileStream? publicationLock;
        while ((publicationLock = TryAcquireLock(documentId, "publish")) is null)
        {
            await Task.Delay(15, cancellationToken).ConfigureAwait(false);
        }

        return publicationLock;
    }

    private FileStream? TryAcquireLock(Guid documentId, string operation)
    {
        // Keep a stable lock file across releases and index directory renames.
        // FileShare.None acquires an exclusive lock on Unix as well as on Windows.
        string lockDirectory = Path.Combine(IndexesDirectory, ".locks");
        RejectLink(new DirectoryInfo(IndexesDirectory));
        RejectLink(new DirectoryInfo(lockDirectory));
        Directory.CreateDirectory(lockDirectory);
        string lockPath = Path.Combine(lockDirectory, $"{documentId:D}.{operation}.lock");
        RejectLink(new FileInfo(lockPath));
        try
        {
            return File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception) when ((exception.HResult & 0xffff) is 11 or 32 or 33 or 35)
        {
            return null;
        }
    }

    private static void DeleteDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        if (directory.LinkTarget is not null)
        {
            directory.Delete();
        }
        else if (directory.Exists)
        {
            directory.Delete(recursive: true);
        }
    }

    private static void RejectLink(FileSystemInfo path)
    {
        if (path.LinkTarget is not null)
        {
            throw new IOException($"The index storage entry is a symbolic link: '{path.FullName}'.");
        }
    }
}
