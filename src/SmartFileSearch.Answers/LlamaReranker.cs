using SmartFileSearch.Core.Answers;

namespace SmartFileSearch.Answers;

public sealed class LlamaReranker(EmbeddingModelOptions options, Func<string, string> resolvePath, TimeProvider clock)
    : IDisposable
{
    public const string DefaultFileName = "Qwen3-Reranker-0.6B-Q8_0.gguf";
    private readonly PooledModel _model = new(options, resolvePath, clock, rank: true);

    public EmbeddingModelInfo Inspect() => _model.Inspect();

    public async Task<float[]?> ScoreAsync(string question, string[] documents, CancellationToken cancellationToken)
    {
        if (Inspect() is not { Status: ModelStatus.Ready, ModelId: string id })
        {
            return null;
        }

        var rows = await _model.RunAsync(id, documents, false, question, cancellationToken).ConfigureAwait(false);
        return rows?.Select(row => row[0]).ToArray();
    }

    public void Dispose() => _model.Dispose();
}
