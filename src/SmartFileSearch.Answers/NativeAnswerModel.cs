using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using LLama;
using LLama.Common;
using LLama.Exceptions;
using LLama.Native;
using LLama.Sampling;
using SmartFileSearch.Core.Answers;

namespace SmartFileSearch.Answers;

internal sealed class NativeAnswerModel(LLamaWeights weights, LLamaContext context, AnswerBackend backend) : ILoadedAnswerModel
{
    private const int ContextTokens = 8192;
    private const int BatchTokens = 1024;
    private const uint Seed = 42;
    private static readonly object ConfigurationGate = new();
    private static bool _configured;

    public AnswerBackend Backend { get; } = backend;
    private bool DisableThinking => weights.Metadata.GetValueOrDefault("general.architecture") == "qwen35";

    public static async Task<ILoadedAnswerModel> LoadAsync(string path, bool cpuOnly, int threads, CancellationToken cancellationToken)
    {
        Configure();
        cancellationToken.ThrowIfCancellationRequested();
        var gpu = OperatingSystem.IsMacOS() ? AnswerBackend.Metal : AnswerBackend.Vulkan;
        string cpuDevice = FindDevice("CPU") ?? throw new InvalidOperationException("The CPU backend is unavailable.");
        string? device = cpuOnly ? null : FindDevice(gpu.ToString());
        if (device is not null)
        {
            var model = await FirstFittingOffloadAsync(
                async () =>
                {
                    var parameters = BuildParameters(path, cpuDevice, null, threads, 0);
                    parameters.VocabOnly = true;
                    using var metadata = await LLamaWeights.LoadFromFileAsync(parameters, cancellationToken).ConfigureAwait(false);
                    string key = metadata.Metadata.GetValueOrDefault("general.architecture") + ".block_count";
                    return int.TryParse(metadata.Metadata.GetValueOrDefault(key), CultureInfo.InvariantCulture, out int count)
                        ? count : 0;
                },
                layers => TryGpuAsync(path, cpuDevice, device, gpu, threads, layers, cancellationToken)).ConfigureAwait(false);
            if (model is not null)
            {
                return model;
            }

            Trace.TraceWarning("Local answer GPU initialization failed. Falling back to CPU.");
        }
        else if (!cpuOnly)
        {
            Trace.TraceInformation("Local answer GPU backend unavailable. Using CPU.");
        }

        return await OpenAsync(path, cpuDevice, null, AnswerBackend.Cpu, threads, 0, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<T?> FirstFittingOffloadAsync<T>(Func<Task<int>> readLayerCount, Func<int, Task<T?>> tryLoad)
        where T : class
    {
        const int allLayers = 999;
        if (await tryLoad(allLayers).ConfigureAwait(false) is { } full)
        {
            return full;
        }

        // Bound the number of full weight loads. A successful attempt keeps its allocated context.
        int layers = Math.Min(allLayers - 1, await readLayerCount().ConfigureAwait(false) / 2);
        for (int attempt = 0; attempt < 2 && layers > 0; attempt++, layers /= 2)
        {
            if (await tryLoad(layers).ConfigureAwait(false) is { } partial)
            {
                return partial;
            }
        }

        return null;
    }

    public int CountTokens(string text) => weights.Tokenize(EscapeControlTokens(text), false, false, LLamaTemplate.Encoding).Length;

    public IEnumerable<string> Generate(AnswerPrompt prompt, int threads, CancellationToken cancellationToken)
    {
        var template = new LLamaTemplate(weights, strict: true) { AddAssistant = true };
        template.Add("system", EscapeControlTokens(prompt.System));
        template.Add("user", EscapeControlTokens(prompt.User));
        string text = LLamaTemplate.Encoding.GetString(template.Apply());
        if (DisableThinking)
        {
            text = CompleteEmptyThinkingBlock(text);
        }
        var tokens = weights.Tokenize(text, true, true, LLamaTemplate.Encoding);
        if (tokens.Length > ContextTokens - prompt.MaxTokens - 1)
        {
            throw new AnswerInputException();
        }

        context.GenerationThreads = threads;
        context.BatchThreads = threads;
        context.NativeHandle.MemoryClear(false);
        using var sampler = new DefaultSamplingPipeline
        {
            Temperature = 0, Seed = Seed, TopK = 1,
            Grammar = new Grammar("""root ::= "NO_ANSWER" | ("ANSWER" | "PARTIAL_ANSWER") "\n" .*""", "root"),
            GrammarOptimization = DefaultSamplingPipeline.GrammarOptimizationMode.Basic
        };
        var decoder = new StreamingTokenDecoder(context) { DecodeSpecialTokens = DisableThinking };
        var batch = new LLamaBatch();
        AbortCallback abort = _ => cancellationToken.IsCancellationRequested;
        NativeApi.llama_set_abort_callback(context.NativeHandle, Marshal.GetFunctionPointerForDelegate(abort), IntPtr.Zero);
        try
        {
            for (int position = 0; position < tokens.Length; position += BatchTokens)
            {
                int count = Math.Min(BatchTokens, tokens.Length - position);
                batch.Clear();
                for (int offset = 0; offset < count; offset++)
                {
                    int index = position + offset;
                    batch.Add(tokens[index], index, LLamaSeqId.Zero, index == tokens.Length - 1);
                }

                Decode(context, batch, cancellationToken);
            }

            for (int generated = 0; generated < prompt.MaxTokens; generated++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var token = sampler.Sample(context.NativeHandle, batch.TokenCount - 1);
                if (token.IsEndOfGeneration(weights.Vocab))
                {
                    yield break;
                }

                decoder.Add(token);
                yield return decoder.Read();
                if (generated + 1 < prompt.MaxTokens)
                {
                    batch.Clear();
                    batch.Add(token, tokens.Length + generated, LLamaSeqId.Zero, true);
                    Decode(context, batch, cancellationToken);
                }
            }
        }
        finally
        {
            NativeApi.llama_set_abort_callback(context.NativeHandle, IntPtr.Zero, IntPtr.Zero);
            GC.KeepAlive(abort);
        }
    }

    private static void Decode(LLamaContext context, LLamaBatch batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = context.Decode(batch);
        cancellationToken.ThrowIfCancellationRequested();
        if (result != DecodeResult.Ok)
        {
            throw new AnswerGenerationException(ModelStatus.Ready);
        }
    }

    internal static string EscapeControlTokens(string text) => text.Replace("<|", "< |", StringComparison.Ordinal)
        .Replace("<think>", "< think>", StringComparison.OrdinalIgnoreCase)
        .Replace("</think>", "< /think>", StringComparison.OrdinalIgnoreCase)
        .Replace("<tool_call>", "< tool_call>", StringComparison.OrdinalIgnoreCase)
        .Replace("</tool_call>", "< /tool_call>", StringComparison.OrdinalIgnoreCase)
        .Replace("<tool_response>", "< tool_response>", StringComparison.OrdinalIgnoreCase)
        .Replace("</tool_response>", "< /tool_response>", StringComparison.OrdinalIgnoreCase)
        .Replace("<tts_", "< tts_", StringComparison.OrdinalIgnoreCase);

    internal static string CompleteEmptyThinkingBlock(string prompt)
    {
        string trimmed = prompt.TrimEnd();
        if (trimmed.EndsWith("</think>", StringComparison.Ordinal))
        {
            return prompt;
        }

        return trimmed.EndsWith("<think>", StringComparison.Ordinal)
            ? trimmed + "\n\n</think>\n\n"
            : prompt + "<think>\n\n</think>\n\n";
    }

    private static async Task<NativeAnswerModel?> TryGpuAsync(string path, string cpuDevice, string gpuDevice,
        AnswerBackend backend, int threads, int layers, CancellationToken cancellationToken)
    {
        try
        {
            return await OpenAsync(path, cpuDevice, gpuDevice, backend, threads, layers, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is LoadWeightsFailedException or RuntimeError or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static async Task<NativeAnswerModel> OpenAsync(string path, string cpuDevice, string? gpuDevice,
        AnswerBackend backend, int threads, int layers, CancellationToken cancellationToken)
    {
        var parameters = BuildParameters(path, cpuDevice, gpuDevice, threads, layers);
        cancellationToken.ThrowIfCancellationRequested();
        var loaded = await LLamaWeights.LoadFromFileAsync(parameters, cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = new LLamaTemplate(loaded, strict: true);
            var context = loaded.CreateContext(parameters);
            Trace.TraceInformation("Local answer model loaded using {0}.", backend);
            return new NativeAnswerModel(loaded, context, backend);
        }
        catch
        {
            loaded.Dispose();
            throw;
        }
    }

    internal static ModelParams BuildParameters(string path, string cpuDevice, string? gpuDevice, int threads, int layers) => new(path)
    {
        Devices = [gpuDevice ?? cpuDevice],
        GpuLayerCount = gpuDevice is null ? 0 : layers,
        OpOffload = gpuDevice is not null,
        NoKqvOffload = gpuDevice is null,
        // The Vulkan flash kernel on RDNA2 takes ~9x longer on a 6k prompt. Keep auto on CPU/Metal.
        FlashAttention = gpuDevice?.StartsWith("Vulkan", StringComparison.OrdinalIgnoreCase) == true ? false : null,
        ContextSize = ContextTokens,
        BatchSize = BatchTokens,
        UBatchSize = BatchTokens,
        Threads = threads,
        BatchThreads = threads
    };

    internal static void Configure()
    {
        lock (ConfigurationGate)
        {
            if (_configured)
            {
                return;
            }

            // Treat native messages as untrusted. Emit only our own fixed load/backend events.
            NativeLibraryConfig.All.WithLogCallback(static (_, _) => { })
                .WithCuda(false).WithVulkan(OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
                .WithAutoFallback(true);
            NativeLogConfig.llama_log_set(static (_, _) => { });
            _configured = true;
        }
    }

    internal static string? FindDevice(string prefix)
    {
        for (nuint index = 0; index < NativeApi.ggml_backend_dev_count(); index++)
        {
            var pointer = NativeApi.ggml_backend_dev_name(NativeApi.ggml_backend_dev_get(index));
            string? name = Marshal.PtrToStringUTF8(pointer);
            if (name?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
            {
                return name;
            }
        }

        return null;
    }

    public void Dispose()
    {
        context.Dispose();
        weights.Dispose();
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal delegate bool AbortCallback(IntPtr data);
}
