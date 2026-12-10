using System.Collections.Immutable;
using System.Text.Json;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Search.Similarities;
using Lucene.Net.Store;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using Directory = System.IO.Directory;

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
    private static readonly System.Threading.Lock ReaderGate = new();
    private static readonly Dictionary<string, CachedReader> Readers = new(PathComparer);
    private readonly HashSet<string> _readPaths = new(PathComparer);
    private bool _disposed;

    public string IndexesDirectory { get; } = Path.GetFullPath(indexesDirectory);

    public Task<Fragment?> GetFragmentAsync(Guid documentId, int fragmentId, CancellationToken cancellationToken) =>
        ReadAsync<Fragment?>(documentId, snapshot =>
        {
            var query = new TermQuery(new Term(FragmentFields.FragmentId, FragmentFields.FormatId(fragmentId)));
            var hits = snapshot.Searcher.Search(query, 1).ScoreDocs;
            return hits.Length == 0 ? null : GetFragment(snapshot, documentId, hits[0].Doc);
        }, cancellationToken);

    public Task<IndexCandidates> FindCandidatesAsync(
        Guid documentId, ParsedQuery query, SearchMode mode, int maxCandidates, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegative(maxCandidates);
        return ReadAsync(documentId, snapshot =>
        {
            Query luceneQuery = CandidateQuery.Build(query, mode);
            var weights = CandidateQuery.GetIdfWeights(snapshot.Reader, query, cancellationToken);
            return new IndexCandidates(Find(snapshot, documentId, luceneQuery, maxCandidates, cancellationToken), weights);
        }, cancellationToken);
    }

    /// <summary>Opens the current index and reads its provenance without consulting the source file.</summary>
    public Task<DocumentRecord> GetPublishedDocumentAsync(Guid documentId, CancellationToken cancellationToken) =>
        ReadAsync(documentId, snapshot =>
        {
            if (snapshot.PublishedDocument is { } published)
            {
                return published;
            }

            var data = snapshot.Reader.IndexCommit.UserData;
            if (!data.TryGetValue(RecordCommitKey, out string? json) ||
                JsonSerializer.Deserialize<DocumentRecord>(json) is not { } record || record.DocumentId != documentId)
            {
                throw new InvalidDataException("Missing or invalid document metadata in the index commit.");
            }

            snapshot.PublishedDocument = record.Stats is null
                ? record
                : record with { Stats = record.Stats with { IndexSizeBytes = GetIndexSize(GetIndexPath(documentId)) } };
            return snapshot.PublishedDocument;
        }, cancellationToken);

    /// <summary>Removes all index files for the document after closing its cached reader.</summary>
    public Task DeleteAsync(Guid documentId, Func<Task> deleteRecord, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var writerLock = AcquireWriterLock(documentId);
            using var publicationLock = await AcquirePublicationLockAsync(documentId, cancellationToken).ConfigureAwait(false);
            lock (ReaderGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = GetIndexPath(documentId);
                CloseReader(path);
                DeleteDirectory(path + BuildingSuffix);
                DeleteDirectory(path + PreviousSuffix);
                DeleteDirectory(path);
            }

            await deleteRecord().ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>Restores an interrupted replacement or removes its temporary files. Active builds are skipped.</summary>
    public Task<bool> TryRecoverAsync(Guid documentId, Func<CancellationToken, Task<bool>> isOrphan,
        CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var writerLock = TryAcquireLock(documentId, "write");
            if (writerLock is null)
            {
                return false;
            }

            using var publicationLock = await AcquirePublicationLockAsync(documentId, cancellationToken).ConfigureAwait(false);
            bool removePublished = await isOrphan(cancellationToken).ConfigureAwait(false);
            lock (ReaderGate)
            {
                string path = GetIndexPath(documentId);
                if (removePublished)
                {
                    CloseReader(path);
                    DeleteDirectory(path);
                    DeleteDirectory(path + PreviousSuffix);
                }
                else
                {
                    RestorePreviousDirectory(path);
                }

                DeleteDirectory(path + BuildingSuffix);
                return true;
            }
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
        ReadAsync(documentId, snapshot => snapshot.Reader.DocFreq(term), cancellationToken);

    internal Task<long> GetTotalTermFreqAsync(Guid documentId, Term term, CancellationToken cancellationToken) =>
        ReadAsync(documentId, snapshot => snapshot.Reader.TotalTermFreq(term), cancellationToken);

    internal Task<int> GetNumDocsAsync(Guid documentId, CancellationToken cancellationToken) =>
        ReadAsync(documentId, snapshot => snapshot.Reader.NumDocs, cancellationToken);

    internal Task<ImmutableArray<IndexCandidate>> SearchAsync(
        Guid documentId, Query query, int maxCandidates, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxCandidates);
        return ReadAsync(documentId, snapshot => Find(snapshot, documentId, query, maxCandidates, cancellationToken),
            cancellationToken);
    }

    public void Dispose()
    {
        lock (ReaderGate)
        {
            foreach (string path in _readPaths)
            {
                CloseReader(path);
            }

            _readPaths.Clear();
            _disposed = true;
        }
    }

    private Task<T> ReadAsync<T>(Guid documentId, Func<CachedReader, T> read, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            using var publicationLock = await AcquirePublicationLockAsync(documentId, cancellationToken).ConfigureAwait(false);
            lock (ReaderGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                string path = GetIndexPath(documentId);
                CachedReader? snapshot = null;
                try
                {
                    snapshot = GetReader(path);
                    if (snapshot.ReadFailure is not null)
                    {
                        throw snapshot.ReadFailure;
                    }

                    T result = read(snapshot);
                    cancellationToken.ThrowIfCancellationRequested();
                    return result;
                }
                catch (Exception exception) when (IsIndexReadFailure(exception))
                {
                    if (snapshot is not null)
                    {
                        snapshot.ReadFailure = exception;
                    }

                    throw new DocumentProcessingException(DocumentErrorCode.CorruptedIndex,
                        $"The index for document {documentId:D} could not be read. Rebuild the index.", exception);
                }
            }
        }, cancellationToken);

    private static bool IsIndexReadFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or JsonException or FormatException
            or ArgumentOutOfRangeException or OverflowException or InvalidDataException;

    private CachedReader GetReader(string path)
    {
        string generation = File.ReadAllText(Path.Combine(path, GenerationFile));
        if (Readers.TryGetValue(path, out var existing) && existing.Generation == generation)
        {
            _readPaths.Add(path);
            return existing;
        }

        CloseReader(path);
        FSDirectory directory = FSDirectory.Open(new DirectoryInfo(path));
        try
        {
            var reader = DirectoryReader.Open(directory);
            var snapshot = new CachedReader(generation, directory, reader);
            Readers.Add(path, snapshot);
            _readPaths.Add(path);
            return snapshot;
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    private static Fragment GetFragment(CachedReader snapshot, Guid documentId, int luceneId) =>
        FragmentFields.Decode(documentId, snapshot.Searcher.Doc(luceneId));

    private static ImmutableArray<IndexCandidate> Find(
        CachedReader snapshot, Guid documentId, Query query, int maxCandidates, CancellationToken cancellationToken)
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

    private Lucene.Net.Store.Lock AcquireWriterLock(Guid documentId) =>
        TryAcquireLock(documentId, "write") ?? throw new DocumentProcessingException(DocumentErrorCode.IndexLocked,
            $"Document {documentId:D} is already being indexed.");

    private async Task<Lucene.Net.Store.Lock> AcquirePublicationLockAsync(
        Guid documentId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Lucene.Net.Store.Lock? publicationLock;
        while ((publicationLock = TryAcquireLock(documentId, "publish")) is null)
        {
            await Task.Delay(15, cancellationToken).ConfigureAwait(false);
        }

        return publicationLock;
    }

    private Lucene.Net.Store.Lock? TryAcquireLock(Guid documentId, string operation)
    {
        // The lock directory stays put while the Lucene directory is renamed.
        var factory = new NativeFSLockFactory(Path.Combine(IndexesDirectory, ".locks"));
        var indexLock = factory.MakeLock($"{documentId:D}.{operation}.lock");
        // Dispose releases the named lock in Lucene even if this handle did not obtain it.
        return indexLock.Obtain() ? indexLock : null;
    }

    private static void CloseReader(string path)
    {
        if (Readers.Remove(path, out var snapshot))
        {
            snapshot.Dispose();
        }
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private sealed class CachedReader(string generation, FSDirectory directory, DirectoryReader reader) : IDisposable
    {
        public string Generation { get; } = generation;
        public DirectoryReader Reader { get; } = reader;
        public IndexSearcher Searcher { get; } = new(reader) { Similarity = new BM25Similarity(1.2f, 0.75f) };
        public Exception? ReadFailure { get; set; }
        public DocumentRecord? PublishedDocument { get; set; }

        public void Dispose()
        {
            try
            {
                Reader.Dispose();
            }
            finally
            {
                directory.Dispose();
            }
        }
    }
}
