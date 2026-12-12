using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Search.Similarities;
using Lucene.Net.Store;
using SmartFileSearch.Core.Documents;

namespace SmartFileSearch.Search.Indexing;

public sealed partial class LuceneDocumentIndex
{
    internal const int ReaderCacheCapacity = 8;
    private static readonly System.Threading.Lock CacheGate = new();
    private static readonly LinkedList<ReaderEntry> ReaderOrder = new();
    private static readonly Dictionary<string, LinkedListNode<ReaderEntry>> Readers = new(PathComparer);

    /// <summary>Reader and searcher for one published generation, valid while the snapshot callback runs.</summary>
    internal sealed class IndexSnapshot(string generation, FSDirectory directory, DirectoryReader reader)
    {
        private int _references = 1;

        internal string Generation { get; } = generation;
        internal DirectoryReader Reader { get; } = reader;
        internal IndexSearcher Searcher { get; } = new(reader) { Similarity = new BM25Similarity(1.2f, 0.75f) };
        internal DocumentRecord? PublishedDocument { get; set; }

        internal IndexSnapshot Retain()
        {
            Interlocked.Increment(ref _references);
            return this;
        }

        internal void Release()
        {
            if (Interlocked.Decrement(ref _references) == 0)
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

    private sealed record ReaderEntry(string Path, LuceneDocumentIndex Owner, IndexSnapshot Snapshot);

    private IndexSnapshot? BorrowReader(string path, string? generation)
    {
        lock (CacheGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Readers.TryGetValue(path, out var existing) && existing.Value.Snapshot.Generation == generation)
            {
                ReaderOrder.Remove(existing);
                ReaderOrder.AddFirst(existing);
                return existing.Value.Snapshot.Retain();
            }

            return null;
        }
    }

    private IndexSnapshot OpenReader(string path, string readablePath, string generation)
    {
        CloseReader(path);
        var directory = FSDirectory.Open(new DirectoryInfo(readablePath));
        IndexSnapshot snapshot;
        try
        {
            snapshot = new IndexSnapshot(generation, directory, DirectoryReader.Open(directory));
        }
        catch
        {
            directory.Dispose();
            throw;
        }

        lock (CacheGate)
        {
            if (_disposed)
            {
                snapshot.Release();
                throw new ObjectDisposedException(nameof(LuceneDocumentIndex));
            }

            if (ReaderOrder.Count == ReaderCacheCapacity)
            {
                RemoveReader(ReaderOrder.Last!);
            }

            Readers.Add(path, ReaderOrder.AddFirst(new ReaderEntry(path, this, snapshot)));
            return snapshot.Retain();
        }
    }

    private static void CloseReader(string path)
    {
        lock (CacheGate)
        {
            if (Readers.TryGetValue(path, out var entry))
            {
                RemoveReader(entry);
            }
        }
    }

    private static void RemoveReader(LinkedListNode<ReaderEntry> entry)
    {
        Readers.Remove(entry.Value.Path);
        ReaderOrder.Remove(entry);
        entry.Value.Snapshot.Release();
    }

    public void Dispose()
    {
        lock (CacheGate)
        {
            _disposed = true;
            for (var entry = ReaderOrder.First; entry is not null;)
            {
                var next = entry.Next;
                if (entry.Value.Owner == this)
                {
                    RemoveReader(entry);
                }

                entry = next;
            }
        }
    }
}
