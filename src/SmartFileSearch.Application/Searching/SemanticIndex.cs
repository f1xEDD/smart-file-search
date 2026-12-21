using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SmartFileSearch.Answers;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Answers;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Search.Indexing;
using Progress = SmartFileSearch.Application.Indexing.IndexingProgress;

namespace SmartFileSearch.Application.Searching;

public sealed class SemanticIndex(LuceneDocumentIndex index, IEmbeddingGenerator generator,
    SmartFileSearchOptions? options = null) : IDisposable
{
    internal static string CheckpointPath(string directory, Guid id) => Path.Combine(directory, $".vectors-{id:N}.partial");

    internal static void DeleteCheckpoint(string checkpoint)
    {
        try { File.Delete(checkpoint); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Checkpoint cleanup failed ({0}).", e.GetType().Name);
        }
    }

    public bool HasEmbeddingModel => generator.Inspect().Status == ModelStatus.Ready;

    public event Action<Guid>? RepairRequested;
    private const int BatchSize = 16;
    private static readonly SemanticIndexOutcome Unavailable = new(false, TimeSpan.Zero, 0, 0);
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Build> _builds = [];
    private readonly Dictionary<Guid, (Guid Generation, string ModelId, FileStamp Stamp)> _invalid = [];
    private CachedVectors? _cache;
    private bool _disposed;

    internal Task<SemanticIndexOutcome>? Start(DocumentRecord document, IProgress<Progress>? progress,
        CancellationToken cancellationToken) => Start(document, progress, true, cancellationToken);

    internal Task<SemanticIndexOutcome>? Start(DocumentRecord document, IProgress<Progress>? progress,
        bool allowCpu, CancellationToken cancellationToken)
    {
        var model = generator.Inspect();
        if (document.IndexState != IndexState.Ready || document.Stats?.FragmentCount is not > 0 ||
            model is not { Status: ModelStatus.Ready, ModelId: string modelId })
        {
            return null;
        }

        lock (_gate)
        {
            if (_disposed || cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            var previous = _builds.GetValueOrDefault(document.DocumentId);
            if (previous is not null && !previous.Cancellation.IsCancellationRequested &&
                previous.IndexedAt == document.IndexedAtUtc && previous.ModelId == modelId)
            {
                return previous.Work;
            }

            previous?.Cancellation.Cancel();
            var build = new Build(document.IndexedAtUtc, modelId, CancellationTokenSource.CreateLinkedTokenSource(cancellationToken));
            _builds[document.DocumentId] = build;
            return build.Work = Task.Run(() => RunAsync(document.DocumentId, build, previous?.Work, progress, allowCpu));
        }
    }

    internal async Task StopAsync(Guid documentId, CancellationToken cancellationToken)
    {
        Task? work;
        lock (_gate)
        {
            _invalid.Remove(documentId);
            var build = _builds.GetValueOrDefault(documentId);
            build?.Cancellation.Cancel();
            work = build?.Work;
            if (_cache?.DocumentId == documentId)
            {
                _cache = null;
            }
        }

        if (work is not null)
        {
            await work.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task<CachedVectors?> GetReadyAsync(Guid documentId, CancellationToken cancellationToken)
    {
        if (generator.Inspect() is not { Status: ModelStatus.Ready, ModelId: string modelId })
        {
            return null;
        }

        try
        {
            var (generation, count) = await index.GetFragmentGenerationAsync(documentId, cancellationToken).ConfigureAwait(false);
            return await GetFileAsync(documentId, generation, count, modelId, fromSearch: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsVectorFailure(exception))
        {
            return null;
        }
    }

    private async Task<CachedVectors?> GetFileAsync(Guid documentId, Guid generation, int count, string modelId,
        bool fromSearch, CancellationToken cancellationToken)
    {
        string path = index.GetVectorPath(documentId);
        var stamp = FileStamp.Read(path);
        if (stamp is null)
        {
            return null;
        }

        var key = (generation, modelId, stamp.Value);
        lock (_gate)
        {
            if (_cache is { } cached && cached.DocumentId == documentId && cached.Generation == generation &&
                cached.ModelId == modelId && cached.Stamp == stamp)
            {
                return cached;
            }

            if (_invalid.GetValueOrDefault(documentId) == key)
            {
                return null;
            }
        }

        var file = await VectorIndexFile.ReadAsync(path, generation, modelId, count, cancellationToken)
            .ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed || FileStamp.Read(path) != stamp)
            {
                return null;
            }

            if (file is null)
            {
                _invalid[documentId] = key;
                if (fromSearch && options?.RepairVectors != false && !_builds.ContainsKey(documentId))
                {
                    if (RepairRequested is { } notify)
                    {
                        notify(documentId);
                        return null;
                    }

                    // The repair belongs to the document, independent of the current search.
                    var repair = new Build(null, modelId, new CancellationTokenSource());
                    _builds.Add(documentId, repair);
                    repair.Work = Task.Run(() => RunAsync(documentId, repair, null, null));
                }

                return null;
            }

            _invalid.Remove(documentId);
            return _cache = new(documentId, generation, modelId, file, stamp.Value);
        }
    }

    private async Task<SemanticIndexOutcome> RunAsync(Guid documentId, Build build, Task? previous,
        IProgress<Progress>? progress, bool allowCpu = true)
    {
        string? temporary = null;
        var cancellationToken = build.Cancellation.Token;
        try
        {
            if (previous is not null)
            {
                await previous.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            var (generation, count) = await index.GetFragmentGenerationAsync(documentId, cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                return Unavailable;
            }

            if (await GetFileAsync(documentId, generation, count, build.ModelId, fromSearch: false, cancellationToken)
                .ConfigureAwait(false) is { } existing)
            {
                return new(true, TimeSpan.Zero, existing.File.StoredBytes, existing.File.MemoryBytes);
            }

            var backend = generator.Inspect().Backend;
            if (backend is null)
            {
                await generator.WarmUpAsync(build.ModelId, cancellationToken).ConfigureAwait(false);
                backend = generator.Inspect().Backend;
            }
            if (!allowCpu && backend is null or AnswerBackend.Cpu)
                return Unavailable with { NeedsCpuApproval = true };

            int batchSize = backend == AnswerBackend.Cpu ? 1 : BatchSize;
            string checkpoint = CheckpointPath(index.IndexesDirectory, documentId);
            await using var journal = new FileStream(checkpoint, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.Delete, 65536, FileOptions.Asynchronous);
            var (file, resumed) = await VectorIndexFile.ResumeAsync(journal, generation, build.ModelId, count,
                cancellationToken).ConfigureAwait(false);
            var elapsed = Stopwatch.StartNew();
            Report(resumed);
            int embedded = 0;
            // Keep only fingerprints and row numbers for repeated inputs, scoped to this generation.
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int offset = resumed; offset < count; offset += batchSize)
            {
                int length = Math.Min(batchSize, count - offset);
                int[] ordinals = [.. Enumerable.Range(offset, length)];
                var fragments = await index.ReadFragmentsAsync(documentId, generation, ordinals, cancellationToken)
                    .ConfigureAwait(false);
                if (fragments is null)
                {
                    return Unavailable;
                }

                var unique = new List<Fragment>(length);
                var originals = new int[length];
                for (int i = 0; i < length; i++)
                {
                    byte[] input = Encoding.UTF8.GetBytes(IEmbeddingGenerator.FragmentInput(fragments[i]));
                    string key = Convert.ToHexString(SHA256.HashData(input));
                    if (!seen.TryGetValue(key, out originals[i]))
                    {
                        originals[i] = offset + i;
                        unique.Add(fragments[i]);
                        if (seen.Count < 4096)
                        {
                            seen.Add(key, originals[i]);
                        }
                    }
                }

                if (unique.Count > 0)
                {
                    var vectors = await generator.EmbedFragmentsAsync(build.ModelId, unique, cancellationToken).ConfigureAwait(false);
                    if (vectors is null || vectors.Length != unique.Count)
                    {
                        return Unavailable;
                    }

                    embedded += vectors.Length;
                    file ??= new VectorIndexFile(vectors[0].Length, count);
                    for (int i = 0; i < unique.Count; i++)
                    {
                        file.Set(unique[i].FragmentId, vectors[i]);
                    }
                }

                for (int i = 0; i < length; i++)
                {
                    if (originals[i] != offset + i)
                    {
                        file!.Copy(originals[i], offset + i);
                    }
                }

                await file!.AppendBatchAsync(journal, generation, build.ModelId, offset, length, cancellationToken)
                    .ConfigureAwait(false);
                Report(offset + length);
            }

            if (file is null || generator.Inspect().ModelId != build.ModelId)
            {
                return Unavailable;
            }

            temporary = Path.Combine(index.IndexesDirectory, $".vectors-{documentId:N}-{Guid.NewGuid():N}.tmp");
            await file.WriteAsync(temporary, generation, build.ModelId, cancellationToken).ConfigureAwait(false);
            if (!await index.PublishVectorFileAsync(documentId, generation, temporary, cancellationToken).ConfigureAwait(false))
            {
                return Unavailable;
            }

            temporary = null;
            lock (_gate)
            {
                if (!_disposed && !cancellationToken.IsCancellationRequested)
                {
                    _invalid.Remove(documentId);
                    if (FileStamp.Read(index.GetVectorPath(documentId)) is { } stamp)
                    {
                        _cache = new(documentId, generation, build.ModelId, file, stamp);
                    }
                }
            }

            await journal.DisposeAsync().ConfigureAwait(false);
            DeleteCheckpoint(checkpoint);
            Report(count, published: true);
            return new(true, elapsed.Elapsed, file.StoredBytes, file.MemoryBytes) { EmbeddedFragments = embedded };

            void Report(int processed, bool published = false) => progress?.Report(new Progress(IndexingStage.Indexing,
                published ? 1 : Math.Min(0.99, processed / (double)count))
            {
                EstimatedRemaining = processed > resumed && processed < count
                    ? elapsed.Elapsed * ((count - processed) / (double)(processed - resumed)) : null,
                IsSemantic = true, ProcessedUnits = processed, TotalUnits = count, Unit = IndexingUnit.Fragments
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Unavailable;
        }
        catch (Exception exception) when (IsVectorFailure(exception) || exception is ObjectDisposedException)
        {
            Trace.TraceWarning("Semantic indexing stopped ({0}).", exception.GetType().Name);
            return Unavailable;
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning("Temporary vector file cleanup failed ({0}).", exception.GetType().Name);
                }
            }

            lock (_gate)
            {
                if (_builds.GetValueOrDefault(documentId) == build)
                {
                    _builds.Remove(documentId);
                }

                build.Cancellation.Dispose();
            }
        }
    }

    internal static bool IsVectorFailure(Exception exception) =>
        exception is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException or DocumentProcessingException;

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _cache = null;
            foreach (var build in _builds.Values)
            {
                build.Cancellation.Cancel();
            }
        }
    }

    internal readonly record struct FileStamp(long Size, DateTime Written)
    {
        public static FileStamp? Read(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? new(info.Length, info.LastWriteTimeUtc) : null;
        }
    }

    internal sealed record CachedVectors(Guid DocumentId, Guid Generation, string ModelId, VectorIndexFile File, FileStamp Stamp);

    private sealed record Build(DateTimeOffset? IndexedAt, string ModelId, CancellationTokenSource Cancellation)
    {
        public Task<SemanticIndexOutcome> Work { get; set; } = Task.FromResult(Unavailable);
    }
}
