using System.Collections.Immutable;
using SmartFileSearch.Core.Answers;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Application.Answers;

public enum AnswerOutcome { Completed, NoAnswer, Disabled, ModelUnavailable, SearchUnavailable, QuestionTooLong, Error, Partial }

public sealed record AnswerCitation(int Number, SearchResult Source)
{
    public ImmutableArray<int> FragmentIds => Source.FragmentIds;
}

public sealed record AnswerTimings(TimeSpan Search, TimeSpan Generation, TimeSpan Total, TimeSpan? FirstText);

public sealed record AnswerResult(
    string Text, ImmutableArray<AnswerCitation> Citations, AnswerOutcome Outcome,
    ModelStatus ModelStatus, AnswerBackend? Backend, AnswerTimings Timings, int InvalidCitationCount = 0)
{
    public bool NoAnswer => Outcome == AnswerOutcome.NoAnswer;
    public bool Unverified => Outcome == AnswerOutcome.Completed && Citations.IsEmpty;
    internal int CitationsBeforeFilter { get; init; }
    public ImmutableArray<AnswerCitation> SearchedSources { get; init; } = [];
}

public sealed record AnswerUpdate(string? Text = null, AnswerResult? Result = null)
{
    /// <summary>The streamed text so far contains at least one validated citation.</summary>
    public bool HasValidCitation { get; init; }
}

public interface IAnswerService
{
    Task<AnswerModelInfo> GetModelInfoAsync(CancellationToken cancellationToken);

    void ResetModelLoadFailure() { }

    Task UnloadAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    IAsyncEnumerable<AnswerUpdate> AskAsync(Guid documentId, string question, CancellationToken cancellationToken);

    IAsyncEnumerable<AnswerUpdate> AskAsync(Guid documentId, string question, SearchSensitivity sensitivity,
        CancellationToken cancellationToken) => AskAsync(documentId, question, cancellationToken);

    IAsyncEnumerable<AnswerUpdate> AskAsync(Guid documentId, string question, SearchSensitivity sensitivity,
        AnswerLength length, CancellationToken cancellationToken) => AskAsync(documentId, question, sensitivity, cancellationToken);
}
