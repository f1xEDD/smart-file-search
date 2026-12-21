using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using SmartFileSearch.Answers;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Answers;
using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Application.Answers;

internal sealed class AnswerService(ISearchService search, IFragmentService fragments, ISettingsStore settings,
    IAnswerGenerator generator, TimeProvider clock) : IAnswerService
{
    private const int ResultCount = 10;
    private readonly object _requestGate = new();
    private CancellationTokenSource? _active;

    public Task<AnswerModelInfo> GetModelInfoAsync(CancellationToken cancellationToken) =>
        generator.GetModelInfoAsync(cancellationToken);

    public void ResetModelLoadFailure() => generator.ResetLoadFailure();

    public Task UnloadAsync(CancellationToken cancellationToken)
    {
        lock (_requestGate)
        {
            _active?.Cancel();
            return generator.UnloadAsync(cancellationToken);
        }
    }

    public IAsyncEnumerable<AnswerUpdate> AskAsync(Guid documentId, string question, CancellationToken cancellationToken) =>
        StartAsync(documentId, question, null, null, cancellationToken);

    public IAsyncEnumerable<AnswerUpdate> AskAsync(Guid documentId, string question, SearchSensitivity sensitivity,
        CancellationToken cancellationToken) => StartAsync(documentId, question, sensitivity, null, cancellationToken);

    public IAsyncEnumerable<AnswerUpdate> AskAsync(Guid documentId, string question, SearchSensitivity sensitivity,
        AnswerLength length, CancellationToken cancellationToken) =>
        StartAsync(documentId, question, sensitivity, length, cancellationToken);

    private async IAsyncEnumerable<AnswerUpdate> StartAsync(Guid documentId, string question, SearchSensitivity? sensitivity,
        AnswerLength? length, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        cancellationToken.ThrowIfCancellationRequested();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_requestGate)
        {
            _active?.Cancel();
            _active = request;
        }

        try
        {
            await foreach (var update in AskCoreAsync(documentId, question.Trim(), sensitivity, length, request.Token).ConfigureAwait(false))
            {
                request.Token.ThrowIfCancellationRequested();
                yield return update;
            }
        }
        finally
        {
            lock (_requestGate)
            {
                if (ReferenceEquals(_active, request))
                {
                    _active = null;
                }
            }
        }
    }

    private async IAsyncEnumerable<AnswerUpdate> AskCoreAsync(Guid documentId, string question, SearchSensitivity? sensitivity,
        AnswerLength? length, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        long start = clock.GetTimestamp();
        TimeSpan searchTime = TimeSpan.Zero;
        long? generationStart = null;
        long? generationFinish = null;
        TimeSpan? firstText = null;
        ImmutableArray<AnswerCitation> offered = [];
        var preferences = await settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        var answerLength = length ?? preferences.AnswerLength;
        int wordLimit = answerLength == AnswerLength.Brief ? 120 : 300;
        var model = await generator.GetModelInfoAsync(cancellationToken).ConfigureAwait(false);
        if (!preferences.AnswersEnabled)
        {
            yield return Final(AnswerOutcome.Disabled);
            yield break;
        }

        var query = new SearchQuery(question, SearchMode.Smart, sensitivity ?? preferences.DefaultSensitivity, ResultCount)
        {
            ReservedSemanticResults = 4
        };
        var found = await search.SearchAsync(documentId, query, recordHistory: false, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        searchTime = clock.GetElapsedTime(start);
        if (found.Status != SearchStatus.Succeeded || found.Response is null)
        {
            yield return Final(AnswerOutcome.SearchUnavailable);
            yield break;
        }

        if (found.Response.NoRelevantResults)
        {
            yield return Final(AnswerOutcome.NoAnswer);
            yield break;
        }

        if (model.Status != ModelStatus.Ready)
        {
            yield return Final(AnswerOutcome.ModelUnavailable);
            yield break;
        }

        var sources = await ReadSourcesAsync(documentId, found.Response.Results, cancellationToken).ConfigureAwait(false);
        searchTime = clock.GetElapsedTime(start);
        if (sources.Count == 0)
        {
            yield return Final(AnswerOutcome.SearchUnavailable);
            yield break;
        }

        AnswerPrompt? CreatePrompt(Func<string, int> count)
        {
            var result = AnswerPromptBuilder.Build(question, sources, count, AnswerPromptBuilder.FragmentBudget, answerLength, cancellationToken);
            offered = result.Citations;
            return result.Prompt;
        }

        generationStart = clock.GetTimestamp();
        var raw = new StringBuilder();
        int displayed = 0;
        await using var updates = generator.GenerateAsync(CreatePrompt, preferences.AnswerMaxThreads, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            AnswerOutcome? failure = null;
            bool more = false;
            try
            {
                more = await updates.MoveNextAsync().ConfigureAwait(false);
            }
            catch (AnswerGenerationException exception)
            {
                model = model with { Status = exception.Status };
                failure = exception.Status == ModelStatus.Ready ? AnswerOutcome.Error : AnswerOutcome.ModelUnavailable;
            }
            catch (AnswerInputException)
            {
                failure = AnswerOutcome.QuestionTooLong;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Trace.TraceWarning("Local answer generation failed ({0}).", exception.GetType().Name);
                failure = AnswerOutcome.Error;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (failure is { } outcome)
            {
                yield return Final(outcome);
                yield break;
            }

            if (!more)
            {
                break;
            }

            raw.Append(updates.Current);
            var preview = AnswerText.Parse(raw.ToString(), offered, wordLimit, streaming: true);
            string safe = preview.Text.TrimEnd();
            if (safe.Length > displayed)
            {
                firstText ??= clock.GetElapsedTime(start);
                yield return new AnswerUpdate(Text: safe[displayed..]) { HasValidCitation = !preview.Citations.IsEmpty };
                displayed = safe.Length;
            }
        }

        generationFinish = clock.GetTimestamp();
        model = await generator.GetModelInfoAsync(cancellationToken).ConfigureAwait(false);
        var answer = AnswerText.Parse(raw.ToString(), offered, wordLimit, streaming: false);
        // Flush an unterminated first sentence or a pending citation.
        if (answer.Text.Length > displayed)
        {
            firstText ??= clock.GetElapsedTime(start);
            yield return new AnswerUpdate(Text: answer.Text[displayed..]) { HasValidCitation = !answer.Citations.IsEmpty };
        }
        yield return Final(answer.Outcome, answer.Text, answer.Citations, answer.Invalid, answer.BeforeFilter);

        AnswerUpdate Final(AnswerOutcome status, string text = "", ImmutableArray<AnswerCitation> citations = default,
            int invalid = 0, int beforeFilter = 0) => new(Result: new(text, citations.IsDefault ? [] : citations, status, model.Status, model.Backend,
                new AnswerTimings(searchTime, generationStart is long stamp
                        ? clock.GetElapsedTime(stamp, generationFinish ?? clock.GetTimestamp()) : TimeSpan.Zero,
                    clock.GetElapsedTime(start), firstText), invalid)
            {
                SearchedSources = status == AnswerOutcome.NoAnswer ? offered : [],
                CitationsBeforeFilter = beforeFilter
            });
    }

    private async Task<List<SearchResult>> ReadSourcesAsync(Guid documentId, ImmutableArray<SearchResult> hits,
        CancellationToken cancellationToken)
    {
        var sources = new List<SearchResult>(ResultCount);
        foreach (var hit in hits.Take(ResultCount))
        {
            if (hit.FragmentIds.IsEmpty)
            {
                continue;
            }

            bool readable = true;
            foreach (int id in hit.FragmentIds)
            {
                var read = await fragments.GetFragmentAsync(documentId, id, cancellationToken).ConfigureAwait(false);
                if (read.Status != FragmentReadStatus.Found)
                {
                    readable = false;
                    break;
                }
            }

            if (readable)
            {
                // A merged search result already removes overlapping text and preserves the source range.
                sources.Add(hit);
            }
        }

        return sources;
    }
}
