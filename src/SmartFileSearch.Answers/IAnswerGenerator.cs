using SmartFileSearch.Core.Answers;

namespace SmartFileSearch.Answers;

public sealed record AnswerPrompt(string System, string User, int MaxTokens = 1000);

/// <summary>Builds a prompt using the tokenizer of the model that will receive it.</summary>
public delegate AnswerPrompt? AnswerPromptFactory(Func<string, int> countTokens);

public interface IAnswerGenerator
{
    Task<AnswerModelInfo> GetModelInfoAsync(CancellationToken cancellationToken);

    void ResetLoadFailure() { }

    Task UnloadAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    IAsyncEnumerable<string> GenerateAsync(AnswerPromptFactory createPrompt, int maxThreads,
        CancellationToken cancellationToken);
}

public sealed class AnswerGenerationException(ModelStatus status) : Exception("Local answer generation failed.")
{
    public ModelStatus Status { get; } = status;
}

public sealed class AnswerInputException() : Exception("The question exceeds the local model context limit.");
