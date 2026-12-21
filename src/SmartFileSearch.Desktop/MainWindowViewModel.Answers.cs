using System.Diagnostics;
using System.Threading.Channels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Answers;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Answers;
using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Desktop;

public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _activeAnswer;
    private Task _answerWork = Task.CompletedTask;
    private AnswerModelInfo _answerModel = new(ModelStatus.Missing, 1);
    private AnswerOutcome? _answerOutcome;

    [ObservableProperty]
    public partial string AnswerText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial IReadOnlyList<AnswerCitation> AnswerCitations { get; private set; } = [];

    [ObservableProperty]
    public partial bool GeneratingAnswer { get; private set; }

    public bool AnswersEnabled
    {
        get => _settings.AnswersEnabled;
        set => UpdateSettings(_settings with { AnswersEnabled = value });
    }

    public bool IsBriefAnswer => _settings.AnswerLength == AnswerLength.Brief;
    public bool IsDetailedAnswer => _settings.AnswerLength == AnswerLength.Detailed;

    [RelayCommand]
    private void SetAnswerLength(AnswerLength length) => UpdateSettings(_settings with { AnswerLength = length });

    public int AnswerMaxThreads
    {
        get => _settings.AnswerMaxThreads;
        set => UpdateSettings(_settings with { AnswerMaxThreads = Math.Clamp(value, 0, 256) });
    }

    public string AnswerThreadHint => Text.Format("AnswerThreadHint", _answerModel.DefaultThreads);

    public string AnswerModelMessage => Text[AnswerModelMessageKey];

    private string AnswerModelMessageKey => _answerModel.Status switch
    {
        ModelStatus.Ready => "AnswerModelReady",
        ModelStatus.LoadFailed => "AnswerModelFailed",
        _ => "AnswerModelMissing"
    };

    public bool CanAskAnswer => AnswersEnabled && _answerModel.Status == ModelStatus.Ready &&
        CanSearch && !string.IsNullOrWhiteSpace(QueryText);

    public bool ShowAnswerBlock => CanAskAnswer && (GeneratingAnswer || _answerOutcome.HasValue);

    public string? AnswerMessage => GeneratingAnswer ? Text["AnswerGenerating"] : _answerOutcome switch
    {
        AnswerOutcome.NoAnswer => Text["AnswerNoAnswer"],
        AnswerOutcome.Partial => Text["AnswerPartial"],
        AnswerOutcome.QuestionTooLong => Text["AnswerQuestionTooLong"],
        AnswerOutcome.Error or AnswerOutcome.SearchUnavailable => Text["AnswerFailed"],
        _ => null
    };

    public bool AnswerUnverified => _answerOutcome == AnswerOutcome.Completed && AnswerCitations.Count == 0;
    public bool AnswerNoAnswer => _answerOutcome == AnswerOutcome.NoAnswer;
    public bool HasSearchedSources => AnswerNoAnswer && AnswerCitations.Count > 0;
    public string AnswerSearchedSources => HasSearchedSources
        ? Text["AnswerSearchedFragments"] + " " + string.Join(' ', AnswerCitations.Select(citation =>
            FormattableString.Invariant($"[{citation.Number}]")))
        : string.Empty;

    [RelayCommand]
    private void RequestAnswer()
    {
        if (CanAskAnswer)
        {
            SubmitQuery();
        }
    }

    private void StartAnswer()
    {
        if (!CanAskAnswer || _openDocumentId is not Guid documentId ||
            _services.GetService<IAnswerService>() is not { } service)
        {
            return;
        }

        CancelAnswer();
        var request = new CancellationTokenSource();
        _activeAnswer = request;
        GeneratingAnswer = true;
        NotifyAnswerPresentation();
        TrackAnswerWork(RunAnswerAsync(service, documentId, QueryText, _sensitivity, _settings.AnswerLength, _pendingSave, request));
    }

    private async Task RunAnswerAsync(IAnswerService service, Guid documentId, string question,
        SearchSensitivity sensitivity, AnswerLength length, Task pendingSave, CancellationTokenSource request)
    {
        var token = request.Token;
        var updates = Channel.CreateUnbounded<AnswerUpdate>(
            new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
        var producer = Task.Run(async () =>
        {
            try
            {
                await pendingSave.WaitAsync(token).ConfigureAwait(false);
                await foreach (var update in service.AskAsync(documentId, question, sensitivity, length, token).ConfigureAwait(false))
                {
                    if (!updates.Writer.TryWrite(update))
                    {
                        break;
                    }
                }
                updates.Writer.TryComplete();
            }
            catch (Exception exception)
            {
                updates.Writer.TryComplete(exception);
            }
        }, CancellationToken.None);

        try
        {
            await foreach (var update in updates.Reader.ReadAllAsync(token))
            {
                if (!ReferenceEquals(_activeAnswer, request))
                {
                    break;
                }

                if (update.Result is { } result)
                {
                    AnswerText = result.Text;
                    AnswerCitations = result.NoAnswer ? result.SearchedSources : result.Citations;
                    _answerOutcome = result.Outcome;
                    _answerModel = _answerModel with { Status = result.ModelStatus, Backend = result.Backend };
                    if (result.Outcome == AnswerOutcome.ModelUnavailable)
                    {
                        StatusKey = AnswerModelMessageKey;
                    }
                }
                else if (update.Text is { } chunk)
                {
                    AnswerText += chunk;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("Local answer presentation failed ({0}).", exception.GetType().Name);
            if (ReferenceEquals(_activeAnswer, request))
            {
                AnswerText = string.Empty;
                _answerOutcome = AnswerOutcome.Error;
            }
        }
        finally
        {
            if (ReferenceEquals(_activeAnswer, request))
            {
                _activeAnswer = null;
                GeneratingAnswer = false;
                NotifyAnswerPresentation();
            }

            await producer;
            request.Dispose();
        }
    }

    [RelayCommand]
    private void CancelAnswer()
    {
        var active = _activeAnswer;
        _activeAnswer = null;
        active?.Cancel();
        bool changed = GeneratingAnswer || _answerOutcome.HasValue;
        GeneratingAnswer = false;
        AnswerText = string.Empty;
        AnswerCitations = [];
        _answerOutcome = null;
        if (changed)
        {
            NotifyAnswerPresentation();
        }
    }

    [RelayCommand]
    private async Task OpenAnswerCitationAsync(AnswerCitation? citation)
    {
        await _searchWork;
        if (citation is null || !ShowAnswerBlock || !AnswerCitations.Contains(citation) ||
            OpenDocument?.Item?.Document is not { } document)
        {
            return;
        }

        var row = Results.FirstOrDefault(item => item.Result.FragmentIds.SequenceEqual(citation.FragmentIds));
        if (row is null)
        {
            row = ResultRow.CreateCitation(Results.Count, citation.Source, document.Format, Text);
            Results = [.. Results, row];
            NotifySearchPresentation();
        }

        if (ReferenceEquals(SelectedResult, row))
        {
            SetPreview(null, citation.Source);
            return;
        }

        _pendingCitation = citation.Source;
        try { SelectedResult = row; }
        finally { _pendingCitation = null; }
    }

    private void TrackAnswerWork(Task work) =>
        _answerWork = _answerWork.IsCompletedSuccessfully ? work : Task.WhenAll(_answerWork, work);

    private async Task RefreshAnswerModelAsync(CancellationToken cancellationToken, bool allowRetry = false)
    {
        if (_services.GetService<IAnswerService>() is { } service)
        {
            try
            {
                if (allowRetry)
                {
                    service.ResetModelLoadFailure();
                }
                var model = await service.GetModelInfoAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                _answerModel = model;
                if (model.Status == ModelStatus.Ready && StatusKey is "AnswerModelFailed" or "AnswerModelMissing")
                {
                    StatusKey = null;
                }
                NotifyAnswerPresentation();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                Trace.TraceWarning("Local answer model inspection failed ({0}).", exception.GetType().Name);
                _answerModel = _answerModel with { Status = ModelStatus.Invalid };
                NotifyAnswerPresentation();
            }
        }
    }

    private void NotifyAnswerPresentation()
    {
        OnPropertyChanged(nameof(AnswersEnabled));
        OnPropertyChanged(nameof(AnswerMaxThreads));
        OnPropertyChanged(nameof(IsBriefAnswer));
        OnPropertyChanged(nameof(IsDetailedAnswer));
        OnPropertyChanged(nameof(AnswerThreadHint));
        OnPropertyChanged(nameof(AnswerModelMessage));
        OnPropertyChanged(nameof(CanAskAnswer));
        OnPropertyChanged(nameof(ShowAnswerBlock));
        OnPropertyChanged(nameof(AnswerMessage));
        OnPropertyChanged(nameof(AnswerUnverified));
        OnPropertyChanged(nameof(AnswerNoAnswer));
        OnPropertyChanged(nameof(HasSearchedSources));
        OnPropertyChanged(nameof(AnswerSearchedSources));
    }
}
