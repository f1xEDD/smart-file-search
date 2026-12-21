using SmartFileSearch.Core.Answers;
using SmartFileSearch.Core.Fragments;

namespace SmartFileSearch.Answers;

public sealed record EmbeddingModelInfo(ModelStatus Status, string? ModelId = null, AnswerBackend? Backend = null);

public sealed record EmbeddingModelOptions(string Path, bool CpuOnly = false)
{
    public const string DefaultFileName = "Qwen3-Embedding-0.6B-Q8_0.gguf";
}

public interface IEmbeddingGenerator
{
    static string FragmentInput(Fragment fragment) => string.Join('\n', fragment.SectionPath.Headings.Append(fragment.Text));

    EmbeddingModelInfo Inspect();
    Task WarmUpAsync(string modelId, CancellationToken cancellationToken) => Task.CompletedTask;
    Task<float[][]?> EmbedFragmentsAsync(string modelId, IReadOnlyList<Fragment> fragments,
        CancellationToken cancellationToken);
    Task<float[]?> EmbedQueryAsync(string modelId, string query, CancellationToken cancellationToken);
}
