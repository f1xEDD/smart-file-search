using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using SmartFileSearch.Core.Answers;

namespace SmartFileSearch.Answers;

public sealed record AnswerModelOptions(string Path, bool CpuOnly = false,
    long MinimumBytes = 1L << 30, long MaximumBytes = 8L << 30)
{
    public const string DefaultFileName = "Qwen3-4B-Instruct-2507-Q4_K_M.gguf";
}

internal interface ILoadedAnswerModel : IDisposable
{
    AnswerBackend Backend { get; }
    int CountTokens(string text);
    IEnumerable<string> Generate(AnswerPrompt prompt, int threads, CancellationToken cancellationToken);
}

public sealed class LlamaAnswerGenerator : IAnswerGenerator, IDisposable
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);
    private readonly AnswerModelOptions _options;
    private readonly Func<string, string> _resolvePath;
    private readonly Func<string, bool, int, CancellationToken, Task<ILoadedAnswerModel>> _load;
    private readonly TimeProvider _clock;
    private readonly ITimer _idleTimer;
    private readonly object _gate = new();
    private Task _worker = Task.CompletedTask;
    private CancellationTokenSource? _active;
    private ILoadedAnswerModel? _model;
    private ModelFile? _loaded;
    private (ModelFile File, long Time)? _failed;
    private long _lastFinish;
    private bool _disposed;

    public LlamaAnswerGenerator(AnswerModelOptions options, Func<string, string> resolvePath, TimeProvider clock)
        : this(options, resolvePath, clock, NativeAnswerModel.LoadAsync) { }

    internal LlamaAnswerGenerator(AnswerModelOptions options, Func<string, string> resolvePath, TimeProvider clock,
        Func<string, bool, int, CancellationToken, Task<ILoadedAnswerModel>> load)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MinimumBytes, 8);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaximumBytes, options.MinimumBytes);
        _options = options;
        _resolvePath = resolvePath;
        _clock = clock;
        _load = load;
        _idleTimer = _clock.CreateTimer(_ => UnloadIdle(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public Task<AnswerModelInfo> GetModelInfoAsync(CancellationToken cancellationToken) => Task.Run(() =>
    {
        var (status, file) = Inspect();
        lock (_gate)
        {
            if (file is not null && IsCoolingDown(file))
            {
                status = ModelStatus.LoadFailed;
            }

            var backend = file is not null && file == _loaded ? _model?.Backend : null;
            return new AnswerModelInfo(status, PhysicalCores.DefaultThreads, backend);
        }
    }, cancellationToken);

    public void ResetLoadFailure()
    {
        lock (_gate)
        {
            _failed = null;
        }
    }

    public Task UnloadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _active?.Cancel();
            var previous = _worker;
            _worker = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                lock (_gate)
                {
                    Unload();
                }
            }, CancellationToken.None);
            return _worker;
        }
    }

    public async IAsyncEnumerable<string> GenerateAsync(AnswerPromptFactory createPrompt, int maxThreads,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(createPrompt);
        cancellationToken.ThrowIfCancellationRequested();
        // The native producer emits at most 400 tokens. Its lifetime does not depend on the reader's pace.
        var chunks = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
        var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = request.Token;
        Task worker;
        lock (_gate)
        {
            if (_disposed)
            {
                request.Dispose();
                throw new ObjectDisposedException(nameof(LlamaAnswerGenerator));
            }

            _active?.Cancel();
            _active = request;
            _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _worker = worker = ProduceAfterAsync(_worker, request, createPrompt, maxThreads, chunks.Writer);
        }

        try
        {
            await foreach (string chunk in chunks.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                yield return chunk;
            }

            token.ThrowIfCancellationRequested();
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_active, request))
                {
                    request.Cancel();
                }
            }

            if (worker.IsCompleted)
            {
                request.Dispose();
            }
            else
            {
                _ = DisposeRequestAsync(worker, request);
            }
        }
    }

    private static async Task DisposeRequestAsync(Task worker, CancellationTokenSource request)
    {
        await worker.ConfigureAwait(false);
        request.Dispose();
    }

    private async Task ProduceAfterAsync(Task previous, CancellationTokenSource request, AnswerPromptFactory createPrompt,
        int maxThreads, ChannelWriter<string> writer)
    {
        Exception? failure = null;
        try
        {
            await previous.ConfigureAwait(false);
            int threads = maxThreads <= 0 ? PhysicalCores.DefaultThreads : Math.Min(maxThreads, Environment.ProcessorCount);
            var model = await Task.Run(() => PrepareAsync(threads, request.Token), request.Token).ConfigureAwait(false);
            await Task.Factory.StartNew(() =>
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                Produce(model, createPrompt, threads, writer, request.Token);
            }, request.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            failure = new OperationCanceledException(request.Token);
        }
        catch (Exception exception)
        {
            if (exception is AnswerGenerationException or AnswerInputException)
            {
                failure = exception;
            }
            else
            {
                Trace.TraceWarning("Local answer inference failed ({0}).", exception.GetType().Name);
                failure = new AnswerGenerationException(ModelStatus.Ready);
            }
        }
        finally
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    Unload();
                }

                if (ReferenceEquals(_active, request))
                {
                    _active = null;
                    if (!_disposed)
                    {
                        _lastFinish = _clock.GetTimestamp();
                        _idleTimer.Change(IdleTimeout, Timeout.InfiniteTimeSpan);
                    }
                }
            }
            writer.TryComplete(failure);
        }
    }

    private async Task<ILoadedAnswerModel> PrepareAsync(int threads, CancellationToken cancellationToken)
    {
        var (status, file) = Inspect();
        if (file is not null)
        {
            return await GetOrLoadAsync(file, threads, cancellationToken).ConfigureAwait(false);
        }

        lock (_gate)
        {
            Unload();
        }
        throw new AnswerGenerationException(status);
    }

    private static void Produce(ILoadedAnswerModel model, AnswerPromptFactory createPrompt, int threads, ChannelWriter<string> writer,
        CancellationToken cancellationToken)
    {
        var prompt = createPrompt(model.CountTokens);
        if (prompt is null)
        {
            return;
        }

        foreach (string chunk in model.Generate(prompt, threads, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (chunk.Length > 0)
            {
                writer.TryWrite(chunk);
            }
        }
    }

    private async Task<ILoadedAnswerModel> GetOrLoadAsync(ModelFile file, int threads, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_loaded == file && _model is { } model)
            {
                return model;
            }
            if (IsCoolingDown(file))
            {
                throw new AnswerGenerationException(ModelStatus.LoadFailed);
            }
            Unload();
        }

        try
        {
            var model = await _load(file.Path, _options.CpuOnly, threads, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                _model = model;
                _loaded = file;
                _failed = null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return model;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            lock (_gate)
            {
                _failed = (file, _clock.GetTimestamp());
            }

            Trace.TraceWarning("Local answer model could not be loaded ({0}).", exception.GetType().Name);
            throw new AnswerGenerationException(ModelStatus.LoadFailed);
        }
    }

    private bool IsCoolingDown(ModelFile file) => _failed is { } failure && file == failure.File &&
        _clock.GetElapsedTime(failure.Time) < RetryDelay;

    private (ModelStatus Status, ModelFile? File) Inspect()
    {
        try
        {
            string path = _resolvePath(_options.Path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long length = stream.Length;
            Span<byte> header = stackalloc byte[8];
            if (length < _options.MinimumBytes || length > _options.MaximumBytes ||
                stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length ||
                !header[..4].SequenceEqual("GGUF"u8) || header[4] is not (2 or 3) ||
                !header[5..].SequenceEqual(new byte[3]))
            {
                return (ModelStatus.Invalid, null);
            }

            return (ModelStatus.Ready, new(path, length, File.GetLastWriteTimeUtc(stream.SafeFileHandle)));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return (ModelStatus.Missing, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (ModelStatus.Invalid, null);
        }
    }

    private void UnloadIdle()
    {
        lock (_gate)
        {
            if (!_disposed && _active is null && _clock.GetElapsedTime(_lastFinish) >= IdleTimeout)
            {
                Unload();
            }
        }
    }

    private void Unload()
    {
        _model?.Dispose();
        _model = null;
        _loaded = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _idleTimer.Dispose();
            _active?.Cancel();
            if (_active is null)
            {
                Unload();
            }
        }
    }

    private sealed record ModelFile(string Path, long Length, DateTime WriteTimeUtc);
}
