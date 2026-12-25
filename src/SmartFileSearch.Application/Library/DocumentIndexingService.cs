using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Infrastructure.Storage;
using SmartFileSearch.Search.Indexing;

using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;
using Progress = SmartFileSearch.Application.Indexing.IndexingProgress;
using RawProgress = SmartFileSearch.Core.Documents.IndexingProgress;

namespace SmartFileSearch.Application.Library;

/// <summary>Coordinates streaming builds, cancellation and progress for one local library.</summary>
public sealed class DocumentIndexingService(
    DocumentLibrary library, SqliteDocumentRegistry registry, IIndexVersionProvider versions,
    IDocumentIndexWriter index, IEnumerable<IDocumentExtractor> extractors, IFragmenter fragmenter, StoragePaths paths,
    IIndexVolumeSpace indexVolumeSpace, SemanticIndex? semanticIndex = null)
    : IIndexingService
{
    private const long LargeDocumentBytes = 500L * 1024 * 1024;
    private const long MinimumIndexSpaceBytes = 32L * 1024 * 1024;
    private static readonly object FlightsGate = new();
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly Dictionary<string, Flight> PathFlights = new(PathComparer);
    private static readonly Dictionary<string, Flight> DocumentFlights = new(PathComparer);
    private static readonly Dictionary<string, TaskCompletionSource> Deletions = new(PathComparer);
    private readonly Dictionary<FileFormat, IDocumentExtractor> _extractors = extractors.ToDictionary(item => item.Format);
    internal Func<string, long?> ReadSourceLength { get; init; } = static path =>
    {
        var source = new FileInfo(path);
        return source.Exists ? source.Length : null;
    };

    internal DocumentInspection Inspect(string path)
    {
        try
        {
            path = LocalPath.Resolve(path);
            if (Directory.Exists(path))
                return new(0, false, 0, DocumentErrorCode.SourceUnavailable) { IsDirectory = true };

            // Open for read permission and sharing checks without reading any content.
            using var source = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long size = ReadSourceLength(path) ?? throw new FileNotFoundException();
            return new(size, size > LargeDocumentBytes, EstimateIndexBytes(size))
            {
                LastWriteUtc = File.GetLastWriteTimeUtc(source)
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(0, false, 0, DocumentErrorCode.SourceUnavailable);
        }
    }

    private static long EstimateIndexBytes(long size) =>
        Math.Max(MinimumIndexSpaceBytes, size > long.MaxValue / 2 ? long.MaxValue : 2 * size);

    public async Task<IndexingOutcome> IndexAsync(string path, IndexingRequest request, IProgress<Progress>? progress,
        CancellationToken cancellationToken)
    {
        var outcome = await IndexLexicalAsync(path, request, progress, cancellationToken).ConfigureAwait(false);
        var semantic = request.BuildSemanticIndex && outcome.Status is IndexingStatus.Indexed or IndexingStatus.Reused &&
            outcome.Document is { } document ? semanticIndex?.Start(document, progress, cancellationToken) : null;
        return semantic is null ? outcome : outcome with { SemanticIndex = semantic };
    }

    private Task<IndexingOutcome> IndexLexicalAsync(string path, IndexingRequest request, IProgress<Progress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string fullPath = Path.GetFullPath(path);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(Cancelled(null));
        }

        var observer = new Observer(progress, request.RawProgress is { } raw ? raw.Report : null, request.Force);
        string key = PathKey(paths.IndexesDirectory, fullPath);
        Flight? active;
        lock (FlightsGate)
        {
            if (!PathFlights.TryGetValue(key, out active))
            {
                var flight = new Flight(cancellationToken);
                flight.Add(observer);
                PathFlights.Add(key, flight);
                flight.Completion = Task.Run(() => RunAsync(key, fullPath, request.Force, flight, flight.Token));
                return flight.Completion;
            }
        }

        return JoinPathAsync(active, fullPath, request, observer, cancellationToken);
    }

    internal async Task<DocumentIndexingResult> IndexAsync(string path, bool force, IProgress<RawProgress>? progress,
        CancellationToken cancellationToken) =>
        (await IndexAsync(path, new IndexingRequest(force) { RawProgress = progress }, null, cancellationToken)
            .ConfigureAwait(false)).ToResult();

    private static string DocumentKey(string indexesDirectory, Guid id) => Path.Combine(indexesDirectory, id.ToString("D"));

    private static string PathKey(string indexesDirectory, string fullPath) => indexesDirectory + '\0' + fullPath;

    private bool HasActiveBuild(Guid id)
    {
        lock (FlightsGate)
        {
            string key = DocumentKey(paths.IndexesDirectory, id);
            return DocumentFlights.ContainsKey(key) || Deletions.ContainsKey(key);
        }
    }

    internal static async Task DeleteAfterBuildAsync(string indexesDirectory, Guid id, string? sourcePath,
        Func<CancellationToken, Task> delete, CancellationToken cancellationToken)
    {
        string key = DocumentKey(indexesDirectory, id);
        var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource? pending;
            Flight? active = null;
            Task? cancelling = null;
            lock (FlightsGate)
            {
                if (!Deletions.TryGetValue(key, out pending))
                {
                    Deletions.Add(key, deleted);
                    active = DocumentFlights.GetValueOrDefault(key);
                    if (active is null && sourcePath is not null)
                    {
                        // A run can be hashing this path before it claims the document ID.
                        active = PathFlights.GetValueOrDefault(PathKey(indexesDirectory, sourcePath));
                    }
                    cancelling = active?.CancelAsync();
                }
            }

            if (pending is not null)
            {
                await pending.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                if (active is not null)
                {
                    await Task.WhenAll(cancelling!, active.Completion).WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                await delete(cancellationToken).ConfigureAwait(false);
                return;
            }
            finally
            {
                lock (FlightsGate)
                {
                    Deletions.Remove(key);
                    deleted.SetResult();
                }
            }
        }
    }

    private async Task<IndexingOutcome> RunAsync(string pathKey, string path, bool force, Flight flight,
        CancellationToken cancellationToken)
    {
        string? documentKey = null;
        try
        {
            string localPath;
            try { localPath = DocumentLibrary.ResolveSourcePath(path); }
            catch (DocumentProcessingException exception) { return flight.Finish(Failed(null, [], exception)); }

            var elapsed = Stopwatch.StartNew();
            try
            {
                flight.Start(GetLargeDocumentMessage(localPath));
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var opened = await library.OpenForIndexingAsync(path, localPath, flight, HasActiveBuild, cancellationToken)
                        .ConfigureAwait(false);
                    flight.Document = opened.Document;
                    string key = DocumentKey(paths.IndexesDirectory, opened.Document.DocumentId);
                    Flight? existing;
                    TaskCompletionSource? deleting;
                    lock (FlightsGate)
                    {
                        existing = DocumentFlights.GetValueOrDefault(key);
                        deleting = Deletions.GetValueOrDefault(key);
                        if (deleting is null && existing is null && !opened.SkippedVerification)
                        {
                            DocumentFlights.Add(key, flight);
                            documentKey = key;
                        }
                    }

                    if (documentKey is not null)
                    {
                        var current = await registry.GetAsync(opened.Document.DocumentId, cancellationToken).ConfigureAwait(false);
                        if (current == opened.Document)
                        {
                            return flight.Finish(await BuildAsync(opened.Document, localPath, force, elapsed, flight, cancellationToken)
                                .ConfigureAwait(false));
                        }

                        // Another flight finished after the registry read that produced this snapshot.
                        lock (FlightsGate)
                        {
                            DocumentFlights.Remove(documentKey);
                            documentKey = null;
                        }
                        continue;
                    }

                    if (deleting is not null)
                    {
                        await deleting.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    else if (existing is not null)
                    {
                        // This path resolves to the same document as the other flight.
                        var outcome = await JoinAsync(existing, new Observer(flight, flight.ForwardRaw, force), cancellationToken)
                            .ConfigureAwait(false);
                        if (!force || outcome.Status != IndexingStatus.Reused)
                        {
                            return flight.Finish(outcome);
                        }
                    }
                    // A deferred open must be repeated if the other flight ended before we joined it.
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                var record = flight.Document ??
                    await library.RecordCancelledOpenAsync(path, localPath, CancellationToken.None).ConfigureAwait(false);
                return flight.Finish(Cancelled(record));
            }
            catch (DocumentProcessingException exception)
            {
                var record = exception.Code == DocumentErrorCode.SourceUnavailable
                    ? await registry.FindByPathAsync(path, CancellationToken.None).ConfigureAwait(false)
                    : null;
                return flight.Finish(Failed(record, [], exception));
            }
        }
        finally
        {
            lock (FlightsGate)
            {
                PathFlights.Remove(pathKey);
                if (documentKey is not null && DocumentFlights.GetValueOrDefault(documentKey) == flight)
                {
                    DocumentFlights.Remove(documentKey);
                }
            }
            flight.Dispose();
        }
    }

    private string? GetLargeDocumentMessage(string path)
    {
        try
        {
            long? size = ReadSourceLength(path);
            return size > LargeDocumentBytes
                ? FormattableString.Invariant($"Large document ({size} bytes). Indexing may take longer.")
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw DocumentLibrary.SourceUnavailable(path, exception);
        }
    }

    private async Task<IndexingOutcome> BuildAsync(DocumentRecord document, string localPath, bool force,
        Stopwatch elapsed, Flight flight, CancellationToken cancellationToken)
    {
        var building = document with { IndexState = IndexState.Building };
        var warnings = ImmutableArray<ExtractionWarning>.Empty;
        bool claimed = false;
        bool published = false;
        var extraction = new Stopwatch();
        long textBytes = 0;
        long blocksRead = 0;
        long requiredBytes = EstimateIndexBytes(document.SizeBytes);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (document.IndexState == IndexState.Building)
            {
                return Failed(document, [], new DocumentProcessingException(DocumentErrorCode.IndexLocked,
                    $"The document is already being indexed: '{document.FilePath}'."));
            }

            if (document.IndexState == IndexState.Ready && !force)
            {
                return new IndexingOutcome(IndexingStatus.Reused, document, []) { Total = elapsed.Elapsed };
            }

            if (document.SizeBytes > LargeDocumentBytes)
            {
                warnings = [new ExtractionWarning(ExtractionWarningCode.LargeDocument, [], document.SizeBytes)];
            }

            if (indexVolumeSpace.GetAvailableBytes(paths.IndexesDirectory) is long availableBytes && availableBytes < requiredBytes)
            {
                throw InsufficientSpace(document, requiredBytes);
            }

            flight.Report(new Progress(IndexingStage.Extracting, 0.08));
            extraction.Start();
            await using var extracted = await ExtractAsync(document, localPath, flight, cancellationToken).ConfigureAwait(false);
            extraction.Stop();
            var source = building with { Metadata = extracted.Metadata };
            var fragments = ReadFragmentsAsync(extracted, cancellationToken);
            IndexStats stats = await index.BuildAsync(source, localPath, fragments, flight, cancellationToken)
                .ConfigureAwait(false);
            // The writer checks cancellation immediately before publishing. After publication finish registering it.
            published = true;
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
                    $"The library record changed during indexing: '{document.FilePath}'.");
            }

            if (!await library.ValidateBuildSourceAsync(ready, localPath, CancellationToken.None).ConfigureAwait(false))
            {
                throw new DocumentProcessingException(DocumentErrorCode.FileChangedDuringIndexing,
                    $"The source changed during indexing: '{document.FilePath}'.");
            }

            warnings = [.. warnings.Concat(extracted.Warnings.Where(warning =>
                warning.Code != ExtractionWarningCode.LargeDocument || warnings.IsEmpty))];
            return new IndexingOutcome(IndexingStatus.Indexed, ready, warnings)
            {
                Total = elapsed.Elapsed, Extraction = extraction.Elapsed, ExtractedTextBytes = textBytes
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !published)
        {
            var state = document.IndexState is IndexState.Ready or IndexState.Stale ? document.IndexState : IndexState.Cancelled;
            return Cancelled(await RestoreRecordAsync(state).ConfigureAwait(false), warnings);
        }
        catch (DocumentProcessingException exception)
        {
            var failure = exception.Code switch
            {
                DocumentErrorCode.CorruptedDocument when !File.Exists(localPath) ||
                    (exception.InnerException is { } cause && HasSourceIoCause(cause)) =>
                    DocumentLibrary.SourceUnavailable(document.FilePath, exception),
                DocumentErrorCode.CorruptedDocument when !LuceneDocumentIndex.SourceMatches(document, localPath) =>
                    new DocumentProcessingException(DocumentErrorCode.FileChangedDuringIndexing,
                        $"The source file changed during indexing: '{document.FilePath}'.", exception),
                DocumentErrorCode.InsufficientDiskSpace when exception.RequiredBytes != requiredBytes =>
                    InsufficientSpace(document, requiredBytes, exception.InnerException ?? exception),
                _ => exception
            };
            var record = failure.Code == DocumentErrorCode.IndexLocked || published
                ? await registry.GetAsync(document.DocumentId, CancellationToken.None).ConfigureAwait(false)
                : await RestoreRecordAsync(failure.Code switch
                {
                    DocumentErrorCode.FileChangedDuringIndexing => IndexState.Stale,
                    DocumentErrorCode.SourceUnavailable => document.IndexState,
                    DocumentErrorCode.IndexStorageFailed or DocumentErrorCode.InsufficientDiskSpace
                        when document.IndexState == IndexState.Stale => IndexState.Stale,
                    _ when document.IndexState == IndexState.Ready => IndexState.Ready,
                    _ => IndexState.Failed
                }).ConfigureAwait(false);
            return Failed(record, warnings, failure);
        }
        catch (Exception exception) when (!published && exception is (IOException or UnauthorizedAccessException))
        {
            var state = document.IndexState is IndexState.Ready or IndexState.Stale ? document.IndexState : IndexState.Failed;
            return Failed(await RestoreRecordAsync(state).ConfigureAwait(false), warnings,
                new DocumentProcessingException(DocumentErrorCode.IndexStorageFailed, exception.Message, exception));
        }
        catch
        {
            if (claimed && !published)
            {
                await RestoreRecordAsync(IndexState.Failed).ConfigureAwait(false);
            }

            throw;
        }

        async Task<DocumentRecord?> RestoreRecordAsync(IndexState state)
        {
            var expected = claimed ? building : document;
            if (!claimed && expected.IndexState == IndexState.Building)
            {
                return expected;
            }

            DocumentRecord next = document with { IndexState = state };
            if (!claimed && next == document)
            {
                return await registry.GetAsync(document.DocumentId, CancellationToken.None).ConfigureAwait(false);
            }
            if (await registry.TrySaveAsync(next, expected, CancellationToken.None).ConfigureAwait(false) ||
                (claimed && await registry.TrySaveAsync(next, building with { IndexState = IndexState.Failed },
                    CancellationToken.None).ConfigureAwait(false)))
            {
                return next;
            }

            return await registry.GetAsync(document.DocumentId, CancellationToken.None).ConfigureAwait(false);
        }

        async IAsyncEnumerable<Fragment> ReadFragmentsAsync(ExtractedDocument extracted,
            [EnumeratorCancellation] CancellationToken token)
        {
            // The writer holds its cross-process lock before consuming this sequence.
            claimed = await registry.TrySaveAsync(building, document, token).ConfigureAwait(false);
            if (!claimed)
            {
                throw new DocumentProcessingException(DocumentErrorCode.IndexLocked,
                    $"The library record changed before indexing: '{document.FilePath}'.");
            }

            long fragments = 0;
            await foreach (var fragment in fragmenter.FragmentAsync(document.DocumentId, ReadBlocksAsync(extracted, token),
                               new ChunkingOptions(), token).ConfigureAwait(false))
            {
                fragments++;
                yield return fragment;
            }

            flight.Report(new Progress(IndexingStage.Fragmenting, 0.93)
            {
                ProcessedUnits = fragments, TotalUnits = fragments, Unit = IndexingUnit.Fragments
            });
            flight.Report(new Progress(IndexingStage.Indexing, 0.95)
            {
                ProcessedUnits = fragments, TotalUnits = fragments, Unit = IndexingUnit.Fragments
            });
        }

        async IAsyncEnumerable<Block> ReadBlocksAsync(ExtractedDocument extracted,
            [EnumeratorCancellation] CancellationToken token)
        {
            await using var reader = extracted.ReadBlocksAsync(token).GetAsyncEnumerator(token);
            while (true)
            {
                extraction.Start();
                bool hasBlock;
                try { hasBlock = await reader.MoveNextAsync().ConfigureAwait(false); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    throw DocumentLibrary.SourceUnavailable(document.FilePath, exception);
                }
                extraction.Stop();
                if (!hasBlock)
                {
                    flight.Report(new Progress(IndexingStage.Fragmenting, 0.93) { Warnings = extracted.Warnings });
                    yield break;
                }

                var block = reader.Current;
                textBytes += Encoding.UTF8.GetByteCount(block.Text) + (blocksRead == 0 ? 0 : 1);
                flight.Report(new RawProgress(IndexingStage.Fragmenting, ++blocksRead, null));
                yield return block;
            }
        }
    }

    private async Task<ExtractedDocument> ExtractAsync(DocumentRecord document, string localPath, IProgress<RawProgress> progress,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _extractors[document.Format].ExtractAsync(localPath, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw DocumentLibrary.SourceUnavailable(document.FilePath, exception);
        }
    }

    private static DocumentProcessingException InsufficientSpace(DocumentRecord document, long requiredBytes,
        Exception? cause = null) =>
        new(DocumentErrorCode.InsufficientDiskSpace,
            FormattableString.Invariant($"Insufficient disk space to index '{document.FileName}'. Required: {requiredBytes} bytes."),
            cause, requiredBytes);

    private static bool HasSourceIoCause(Exception exception) =>
        exception is IOException and not EndOfStreamException or UnauthorizedAccessException ||
        exception is not (EndOfStreamException or InvalidDataException) &&
        exception.InnerException is { } cause && HasSourceIoCause(cause);

    private async Task<IndexingOutcome> JoinPathAsync(Flight flight, string path, IndexingRequest request, Observer observer,
        CancellationToken cancellationToken)
    {
        var outcome = await JoinAsync(flight, observer, cancellationToken).ConfigureAwait(false);
        return request.Force && outcome.Status == IndexingStatus.Reused
            ? await IndexAsync(path, request, observer.Progress, cancellationToken).ConfigureAwait(false)
            : outcome;
    }

    private static async Task<IndexingOutcome> JoinAsync(Flight flight, Observer observer, CancellationToken cancellationToken)
    {
        flight.Add(observer);
        try
        {
            return await flight.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Cancelled(flight.Document);
        }
        finally
        {
            flight.Remove(observer);
        }
    }

    private static IndexingOutcome Cancelled(DocumentRecord? document, ImmutableArray<ExtractionWarning> warnings = default) =>
        new(IndexingStatus.Cancelled, document, warnings.IsDefault ? [] : warnings);

    private static IndexingOutcome Failed(DocumentRecord? document, ImmutableArray<ExtractionWarning> warnings,
        DocumentProcessingException exception) =>
        new(IndexingStatus.Failed, document, warnings, exception.Code, exception.Message)
        {
            RequiredBytes = exception.RequiredBytes, Failure = exception
        };

    private sealed class Observer(IProgress<Progress>? progress, Action<RawProgress>? reportRaw, bool force)
    {
        private readonly object _gate = new();
        private long _sequence;

        public IProgress<Progress>? Progress => progress;
        public Action<RawProgress>? ReportRaw => reportRaw;

        public void Report(Progress value, long sequence, bool reused = false)
        {
            lock (_gate)
            {
                if (sequence > _sequence)
                {
                    _sequence = sequence;
                    if (!reused || !force)
                    {
                        progress?.Report(value);
                    }
                }
            }
        }
    }

    private sealed class Flight(CancellationToken starterToken) : IProgress<RawProgress>, IProgress<Progress>, IDisposable
    {
        private readonly CancellationTokenSource _cancellation = CancellationTokenSource.CreateLinkedTokenSource(starterToken);
        private Task? _cancellationNotification;
        private readonly object _observersGate = new();
        private volatile Observer[] _observers = [];
        private Progress _current = new(IndexingStage.Hashing, 0);
        private bool _reused;
        private long _sequence;
        private long _lastReport;

        public volatile DocumentRecord? Document;
        public Task<IndexingOutcome> Completion { get; set; } = null!;
        public CancellationToken Token => _cancellation.Token;

        public Task CancelAsync() => _cancellationNotification ??= _cancellation.CancelAsync();

        public void Dispose()
        {
            if (_cancellationNotification is { IsCompleted: false } pending)
            {
                _ = DisposeAfterCancellationAsync(pending);
                return;
            }

            _cancellation.Dispose();
        }

        private async Task DisposeAfterCancellationAsync(Task pending)
        {
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Trace.TraceWarning("An indexing cancellation callback failed: {0}", exception.GetType().Name);
            }
            finally
            {
                _cancellation.Dispose();
            }
        }

        public void Add(Observer observer)
        {
            Progress current;
            long sequence;
            bool reused;
            lock (_observersGate)
            {
                _observers = [.. _observers, observer];
                current = _current;
                sequence = _sequence;
                reused = _reused;
            }

            observer.Report(current, sequence, reused);
        }

        public void Remove(Observer observer)
        {
            lock (_observersGate)
            {
                _observers = [.. _observers.Where(item => !ReferenceEquals(item, observer))];
            }
        }

        public void ForwardRaw(RawProgress value)
        {
            foreach (var observer in _observers)
            {
                observer.ReportRaw?.Invoke(value);
            }
        }

        public void Report(RawProgress value)
        {
            ForwardRaw(value);
            // Raw progress counts work in the streaming pipeline while UI stages advance at its boundaries.
            if (value.Stage is IndexingStage.Fragmenting or IndexingStage.Indexing)
            {
                return;
            }

            double units = value.TotalUnits is > 0 ? Math.Clamp(value.ProcessedUnits / (double)value.TotalUnits.Value, 0, 1) : 0;
            double fraction = value.Stage switch
            {
                IndexingStage.Hashing => units * 0.08,
                IndexingStage.Extracting => 0.08 + units * 0.85,
                IndexingStage.Committing => 0.97,
                _ => 0.08
            };
            var unit = value.Stage switch
            {
                IndexingStage.Hashing => IndexingUnit.Bytes,
                IndexingStage.Extracting when Document?.Format == FileFormat.Pdf => IndexingUnit.Pages,
                IndexingStage.Extracting => IndexingUnit.Bytes,
                _ => (IndexingUnit?)null
            };
            Update(new Progress(value.Stage, fraction, value.Message)
            {
                ProcessedUnits = value.ProcessedUnits, TotalUnits = value.TotalUnits, Unit = unit
            });
        }

        public void Report(Progress value) => Update(value);

        public void Start(string? message)
        {
            if (message is not null)
            {
                ForwardRaw(new RawProgress(IndexingStage.Hashing, 0, null, message));
            }

            Update(new Progress(IndexingStage.Hashing, 0, message), alwaysReport: true);
        }

        public IndexingOutcome Finish(IndexingOutcome outcome)
        {
            Document = outcome.Document;
            Update(new Progress(IndexingStage.Hashing, outcome.Status is IndexingStatus.Indexed or IndexingStatus.Reused ? 1 : 0)
                { Warnings = outcome.Warnings },
                alwaysReport: true, reused: outcome.Status == IndexingStatus.Reused);
            return outcome;
        }

        private void Update(Progress value, bool alwaysReport = false, bool reused = false)
        {
            Progress current;
            Observer[] observers;
            long sequence;
            lock (_observersGate)
            {
                bool stageChanged = value.Stage > _current.Stage;
                var counters = stageChanged || (value.Stage == _current.Stage && value.Unit is not null) ? value : _current;
                current = counters with
                {
                    Fraction = Math.Max(_current.Fraction, value.Fraction),
                    Message = value.Message ?? _current.Message,
                    Warnings = value.Warnings.IsDefaultOrEmpty ? _current.Warnings : value.Warnings
                };
                _current = current;
                _reused = reused;
                sequence = ++_sequence;
                long now = Stopwatch.GetTimestamp();
                bool completedUnits = value.TotalUnits is > 0 && value.ProcessedUnits == value.TotalUnits;
                if (!alwaysReport && !stageChanged && !completedUnits &&
                    Stopwatch.GetElapsedTime(_lastReport, now) < TimeSpan.FromMilliseconds(100))
                {
                    return;
                }

                _lastReport = now;
                observers = _observers;
                _current = current with { Message = null };
            }

            foreach (var observer in observers)
            {
                observer.Report(current, sequence, reused);
            }
        }
    }
}
