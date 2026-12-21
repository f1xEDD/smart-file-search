using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Text;
using LLama;
using LLama.Exceptions;
using LLama.Native;
using SmartFileSearch.Core.Answers;
using SmartFileSearch.Core.Fragments;

namespace SmartFileSearch.Answers;

public sealed class LlamaEmbeddingGenerator(EmbeddingModelOptions options, Func<string, string> resolvePath,
    TimeProvider clock) : IEmbeddingGenerator, IDisposable
{
    private readonly PooledModel _model = new(options, resolvePath, clock, rank: false);

    public EmbeddingModelInfo Inspect() => _model.Inspect();
    public Task WarmUpAsync(string modelId, CancellationToken cancellationToken) =>
        _model.EmbedAsync(modelId, [], query: true, cancellationToken);

    public Task<float[][]?> EmbedFragmentsAsync(string modelId, IReadOnlyList<Fragment> fragments,
        CancellationToken cancellationToken) => _model.EmbedFragmentsAsync(modelId, fragments, cancellationToken);

    public async Task<float[]?> EmbedQueryAsync(string modelId, string query, CancellationToken cancellationToken) =>
        (await _model.EmbedAsync(modelId, [query], query: true, cancellationToken).ConfigureAwait(false))?[0];

    public void Dispose() => _model.Dispose();
}

internal sealed class PooledModel(EmbeddingModelOptions options, Func<string, string> resolvePath,
    TimeProvider clock, bool rank) : IDisposable
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);
    private static readonly SemaphoreSlim SharedInference = new(1, 1);
    private readonly SemaphoreSlim _inference = new(1, 1);
    private readonly SemaphoreSlim _builders = new(1, 1);
    private readonly Lock _state = new();
    private LoadedModel? _model;
    private ITimer? _timer;
    private string? _cpuModel;
    private string? _failedModel;
    private long _failedAt;
    private long _lastUse;
    private bool _disposed;

    public EmbeddingModelInfo Inspect()
    {
        var (status, file) = ReadModel();
        lock (_state)
        {
            if (file is not null && _failedModel == file.Id && clock.GetElapsedTime(_failedAt) < RetryDelay)
            {
                status = ModelStatus.LoadFailed;
            }

            // Retain the last CPU fallback across idle unloads. A cold GPU must be
            // confirmed on load because it can fall back to CPU.
            AnswerBackend? backend = file is null ? null : _model?.Id == file.Id ? _model.Backend :
                options.CpuOnly || _cpuModel == file.Id ? AnswerBackend.Cpu : null;
            return new(status, file?.Id, backend);
        }
    }

    public async Task<float[][]?> EmbedFragmentsAsync(string modelId, IReadOnlyList<Fragment> fragments,
        CancellationToken cancellationToken)
    {
        var result = new List<float[]>(fragments.Count);
        // Keep at most one build batch queued. Interactive callers bypass this gate and
        // enter the inference queue before the next slice. Unknown backends start conservatively.
        await _builders.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var slice in fragments.Chunk(Inspect().Backend is null or AnswerBackend.Cpu ? 1 : 4))
            {
                var vectors = await EmbedAsync(modelId, [.. slice.Select(IEmbeddingGenerator.FragmentInput)],
                    query: false, cancellationToken).ConfigureAwait(false);
                if (vectors is null)
                {
                    return null;
                }

                result.AddRange(vectors);
            }

            return [.. result];
        }
        finally
        {
            _builders.Release();
        }
    }

    public Task<float[][]?> EmbedAsync(string modelId, string[] inputs, bool query, CancellationToken cancellationToken) =>
        RunAsync(modelId, inputs, query, null, cancellationToken);

    public Task<float[][]?> RunAsync(string modelId, string[] inputs, bool query, string? rankQuestion,
        CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            await _inference.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var (status, file) = ReadModel();
                if (status != ModelStatus.Ready || file is null || file.Id != modelId)
                {
                    return null;
                }

                LoadedModel? model;
                lock (_state)
                {
                    if (_disposed || (_failedModel == modelId && clock.GetElapsedTime(_failedAt) < RetryDelay))
                    {
                        return null;
                    }

                    if (_model is not null && _model.Id != modelId)
                    {
                        Unload();
                    }

                    model = _model;
                }

                if (model is null)
                {
                    try
                    {
                        // The load belongs to the generator, not to the current keystroke.
                        model = await LoadAsync(file, CancellationToken.None).ConfigureAwait(false);
                        lock (_state)
                        {
                            _model = model;
                            _cpuModel = model.Backend == AnswerBackend.Cpu ? modelId : null;
                            _failedModel = null;
                        }
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        lock (_state)
                        {
                            _failedModel = modelId;
                            _failedAt = clock.GetTimestamp();
                        }

                        Trace.TraceWarning("Local pooled model could not be loaded ({0}).", exception.GetType().Name);
                        return null;
                    }
                }

                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await SharedInference.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try { return model.Embed(inputs, query, rankQuestion, cancellationToken); }
                    finally { SharedInference.Release(); }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    Trace.TraceWarning("Local pooled inference failed ({0}).", exception.GetType().Name);
                    return null;
                }
            }
            finally
            {
                lock (_state)
                {
                    if (_disposed)
                    {
                        Unload();
                    }
                    else if (_model is not null)
                    {
                        _lastUse = clock.GetTimestamp();
                        _timer ??= clock.CreateTimer(_ => _ = UnloadIdleAsync(), null,
                            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                        _timer.Change(IdleTimeout, Timeout.InfiniteTimeSpan);
                    }

                    _inference.Release();
                }
            }
        }, cancellationToken);

    private async Task<LoadedModel> LoadAsync(ModelFile file, CancellationToken cancellationToken)
    {
        NativeAnswerModel.Configure();
        string cpu = NativeAnswerModel.FindDevice("CPU") ?? throw new InvalidOperationException("CPU backend unavailable.");
        var backend = OperatingSystem.IsMacOS() ? AnswerBackend.Metal : AnswerBackend.Vulkan;
        if (!options.CpuOnly && NativeAnswerModel.FindDevice(backend.ToString()) is { } gpu)
        {
            try
            {
                return await LoadedModel.OpenAsync(rank, file, cpu, gpu, backend, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is LoadWeightsFailedException or RuntimeError or InvalidOperationException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Trace.TraceWarning("Local pooled GPU initialization failed. Using CPU.");
            }
        }

        return await LoadedModel.OpenAsync(rank, file, cpu, null, AnswerBackend.Cpu, cancellationToken).ConfigureAwait(false);
    }

    private (ModelStatus Status, ModelFile? File) ReadModel()
    {
        try
        {
            string path = resolvePath(options.Path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Span<byte> header = stackalloc byte[8];
            if (stream.Length < 64 || stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length ||
                !header[..4].SequenceEqual("GGUF"u8) || BinaryPrimitives.ReadInt32LittleEndian(header[4..]) is not (2 or 3))
            {
                return (ModelStatus.Invalid, null);
            }

            return (ModelStatus.Ready, new(path, ModelIdentity.Read(stream)));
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

    private async Task UnloadIdleAsync()
    {
        await _inference.WaitAsync().ConfigureAwait(false);
        lock (_state)
        {
            try
            {
                if (_disposed || clock.GetElapsedTime(_lastUse) >= IdleTimeout)
                {
                    Unload();
                }
            }
            finally
            {
                _inference.Release();
            }
        }
    }

    private void Unload()
    {
        _model?.Dispose();
        _model = null;
    }

    public void Dispose()
    {
        lock (_state)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer?.Dispose();
            if (_inference.CurrentCount != 0)
            {
                Unload();
            }
        }
    }

    private sealed record ModelFile(string Path, string Id);

    private sealed class LoadedModel(string id, LLamaWeights weights, LLamaContext context, AnswerBackend backend)
        : IDisposable
    {
        private const int TokenCapacity = 1024;
        private const int BatchCapacity = 2048;
        private const int SequenceCapacity = 4;
        private const string QueryInstruction = "Instruct: Given a question, retrieve a passage that answers the question\nQuery: ";
        private readonly LLamaBatch _batch = new();
        private readonly bool _queryInstruction = weights.Metadata.GetValueOrDefault("general.architecture") == "qwen3";
        public string Id { get; } = id;
        public AnswerBackend Backend { get; } = backend;

        public static async Task<LoadedModel> OpenAsync(bool rank, ModelFile file, string cpu, string? gpu, AnswerBackend backend,
            CancellationToken cancellationToken)
        {
            var parameters = NativeAnswerModel.BuildParameters(file.Path, cpu, gpu,
                PhysicalCores.DefaultThreads, gpu is null ? 0 : 999);
            // Separate KV lanes avoid computing attention across unrelated fragments.
            parameters.ContextSize = TokenCapacity * SequenceCapacity;
            parameters.SeqMax = SequenceCapacity;
            parameters.KVUnified = false;
            parameters.BatchSize = BatchCapacity;
            parameters.UBatchSize = BatchCapacity;
            parameters.Embeddings = true;
            var weights = await LLamaWeights.LoadFromFileAsync(parameters, cancellationToken).ConfigureAwait(false);
            try
            {
                var context = weights.CreateContext(parameters);
                var pooling = context.NativeHandle.PoolingType;
                if (pooling is LLamaPoolingType.None or LLamaPoolingType.Unspecified ||
                    (pooling == LLamaPoolingType.Rank) != rank ||
                    (rank && !weights.Metadata.ContainsKey("tokenizer.chat_template.rerank")))
                {
                    context.Dispose();
                    throw new InvalidOperationException("The model does not provide pooled embeddings.");
                }

                return new(file.Id, weights, context, backend);
            }
            catch
            {
                weights.Dispose();
                throw;
            }
        }

        private LLamaToken[] RankTokens(string question, string document, int limit)
        {
            string template = weights.Metadata["tokenizer.chat_template.rerank"];
            int split = template.IndexOf("{document}", StringComparison.Ordinal);
            string prefix = template[..split].Replace("{query}", NativeAnswerModel.EscapeControlTokens(question),
                StringComparison.Ordinal);
            var head = weights.Tokenize(prefix, true, true, Encoding.UTF8);
            var body = weights.Tokenize(document, false, false, Encoding.UTF8);
            var tail = weights.Tokenize(template[(split + "{document}".Length)..], false, true, Encoding.UTF8);
            int room = limit - head.Length - tail.Length;
            if (room <= 0)
            {
                throw new AnswerInputException();
            }

            return [.. head, .. body.AsSpan(0, Math.Min(body.Length, room)), .. tail];
        }

        public float[][] Embed(string[] inputs, bool query, string? rankQuestion, CancellationToken cancellationToken)
        {
            var outputs = new float[inputs.Length][];
            int maxTokens = Math.Min(TokenCapacity, (int)weights.ContextSize);
            int submitted = 0;
            int sequences = 0;
            NativeAnswerModel.AbortCallback abort = _ => cancellationToken.IsCancellationRequested;
            NativeApi.llama_set_abort_callback(context.NativeHandle, Marshal.GetFunctionPointerForDelegate(abort), IntPtr.Zero);
            try
            {
                _batch.Clear();
                foreach (string input in inputs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var tokens = rankQuestion is not null ? RankTokens(rankQuestion, input, maxTokens) :
                        weights.Tokenize(query && _queryInstruction ? QueryInstruction + input : input,
                        true, false, Encoding.UTF8);
                    if (sequences == SequenceCapacity || _batch.TokenCount + Math.Min(maxTokens, tokens.Length) > BatchCapacity)
                    {
                        Flush();
                    }

                    var sequence = (LLamaSeqId)sequences++;
                    int count = Math.Min(maxTokens, tokens.Length);
                    for (int i = 0; i < count; i++)
                    {
                        // Preserve the model's automatic trailing token when truncating, e.g. BGE's SEP.
                        int tokenIndex = i == count - 1 && tokens[^1].IsEndOfGeneration(weights.Vocab) ? tokens.Length - 1 : i;
                        _batch.Add(tokens[tokenIndex], i, sequence, true);
                    }
                }

                if (sequences != 0)
                {
                    Flush();
                }

                return outputs;
            }
            finally
            {
                NativeApi.llama_set_abort_callback(context.NativeHandle, IntPtr.Zero, IntPtr.Zero);
                GC.KeepAlive(abort);
            }

            void Flush()
            {
                context.NativeHandle.MemoryClear(false);
                bool succeeded = weights.NativeHandle.HasEncoder
                    ? context.Encode(_batch) == EncodeResult.Ok
                    : context.Decode(_batch) == DecodeResult.Ok;
                cancellationToken.ThrowIfCancellationRequested();
                if (!succeeded)
                {
                    throw new InvalidOperationException("Embedding batch failed.");
                }

                for (int sequence = 0; sequence < sequences; sequence++)
                {
                    var pooled = context.NativeHandle.GetEmbeddingsSeq((LLamaSeqId)sequence);
                    if (rankQuestion is not null)
                    {
                        if (pooled.IsEmpty || !float.IsFinite(pooled[0]))
                        {
                            throw new InvalidOperationException("Invalid rank score.");
                        }

                        outputs[submitted++] = [pooled[0]];
                        continue;
                    }

                    float[] vector = pooled.ToArray();
                    float norm = TensorPrimitives.Norm(vector);
                    if (norm <= 0 || !float.IsFinite(norm))
                    {
                        throw new InvalidOperationException("Invalid embedding vector.");
                    }

                    TensorPrimitives.Divide(vector, norm, vector);
                    outputs[submitted++] = vector;
                }

                _batch.Clear();
                sequences = 0;
            }
        }

        public void Dispose()
        {
            context.Dispose();
            weights.Dispose();
        }
    }
}
