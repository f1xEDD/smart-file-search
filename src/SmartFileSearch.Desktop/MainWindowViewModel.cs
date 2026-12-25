using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Answers;
using SmartFileSearch.Application;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.History;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Desktop.Resources;

namespace SmartFileSearch.Desktop;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly AppLanguage _systemLanguage = LocalizedText.ResolveSystemLanguage(CultureInfo.CurrentUICulture);
    private readonly IServiceProvider _services;
    private readonly IFolderLauncher _folderLauncher;
    private readonly TimeProvider _clock;
    private ImmutableArray<DocumentListItem> _documents = [];
    private ImmutableArray<QueryHistoryItem> _recentQueries = [];
    private DictionaryReport? _dictionaryReport;
    private AppSettings _settings = new();
    private Guid? _openDocumentId;
    private bool _settingsOpen;
    private ThemeVariant _systemTheme = ThemeVariant.Light;
    private Task _pendingSave = Task.CompletedTask;

    public MainWindowViewModel(IServiceProvider services, SmartFileSearchOptions options, IFolderLauncher folderLauncher,
        TimeProvider clock)
    {
        _services = services;
        _folderLauncher = folderLauncher;
        _clock = clock;
        DataDirectory = options.DataDirectory;
        Text = new LocalizedText(_systemLanguage);
    }

    [ObservableProperty]
    public partial LocalizedText Text { get; private set; }

    [ObservableProperty]
    public partial string Filter { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLoading { get; private set; } = true;

    [ObservableProperty]
    public partial bool HasStartupError { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStart), nameof(ShowDocument), nameof(ShowHistory))]
    [NotifyCanExecuteChangedFor(nameof(ChooseFileCommand))]
    public partial bool IsReady { get; private set; }

    [ObservableProperty]
    public partial ThemeVariant Theme { get; private set; } = ThemeVariant.Default;

    [ObservableProperty]
    public partial bool ConfirmingClear { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusMessage), nameof(HasStatusMessage))]
    public partial string? StatusKey { get; private set; }

    public string DataDirectory { get; }
    public bool HasStatusMessage => StatusKey is not null;
    public string? StatusMessage => StatusKey is { } key ? Text[key] : null;
    public int AnswerHeight
    {
        get => _settings.AnswerHeight;
        set => UpdateSettings(_settings with { AnswerHeight = value });
    }

    public bool ShowSettings => _settingsOpen;
    public bool ShowStart => IsReady && !_settingsOpen && !HasDocumentPage;
    public bool ShowDocument => IsReady && !_settingsOpen && HasDocumentPage;
    public string ToolbarTitle => ShowSettings ? Text["Settings"] :
        OpenDocument?.Name ?? (_notice is null && BatchSummary is null ? Text["Start"] : _noticeName ?? Text["OpenDocumentTitle"]);
    public string OpenShortcut => Text.Format("KeyOpen", PrimaryModifier);
    public bool IsRussian => Text.Culture.TwoLetterISOLanguageName == "ru";
    public bool IsEnglish => !IsRussian;
    public bool IsLight => Theme == ThemeVariant.Light;
    public bool IsDark => Theme == ThemeVariant.Dark;
    public bool IsSmart => _settings.DefaultMode == SearchMode.Smart;
    public bool IsExact => !IsSmart;
    public bool IsLow => _settings.DefaultSensitivity == SearchSensitivity.Low;
    public bool IsMedium => _settings.DefaultSensitivity == SearchSensitivity.Medium;
    public bool IsHigh => _settings.DefaultSensitivity == SearchSensitivity.High;
    public bool IsTen => _settings.MaxResults == 10;
    public bool IsTwenty => _settings.MaxResults == 20;
    public bool IsFifty => _settings.MaxResults == 50;
    public string TenLabel => 10.ToString(Text.Culture);
    public string TwentyLabel => 20.ToString(Text.Culture);
    public string FiftyLabel => 50.ToString(Text.Culture);
    public bool ShowHistory => IsReady && HistoryEnabled;
    public IReadOnlyList<QueryHistoryItem> RecentQueries => _recentQueries;
    public IReadOnlyList<RecentQueryRow> RecentQueryRows => _recentQueries.Select(item => new RecentQueryRow(item,
        item.Mode == SearchMode.Exact ? Text["Exact"] : null,
        _documents.FirstOrDefault(document => document.Document.DocumentId == item.DocumentId)?.Document.FileName
            ?? Text["SearchDocumentMissing"])).ToArray();
    public bool NoRecentQueries => _recentQueries.IsEmpty;
    public bool NoDictionaries => Dictionaries.Count == 0;
    public IReadOnlyList<SettingsRow> Dictionaries { get; private set; } = [];
    public IReadOnlyList<string> DictionaryWarnings { get; private set; } = [];
    public IReadOnlyList<SettingsRow> Shortcuts { get; private set; } = [];
    public IReadOnlyList<DocumentRow> VisibleDocuments { get; private set; } = [];
    public bool NoVisibleDocuments => IsReady && VisibleDocuments.Count == 0;
    public string EmptyDocumentsText => _documents.IsEmpty && _indexingRow is null ? Text["NoDocuments"] : Text["NoFilterMatches"];
    public DocumentRow? OpenDocument { get; private set; }

    public DocumentRow? SelectedDocument
    {
        get => ShowDocument ? VisibleDocuments.FirstOrDefault(row => row.Id == _openDocumentId) : null;
        set
        {
            if (value is null || (value.Id == _openDocumentId && !_settingsOpen && _notice is null))
            {
                return;
            }

            _openDocumentId = value.Id;
            OpenDocument = value;
            _settingsOpen = false;
            ConfirmingClear = false;
            RestoreDocumentNotice(value.Id);
            RefreshDocumentPage();
            OnPageNavigated();
        }
    }

    public bool HistoryEnabled
    {
        get => _settings.HistoryEnabled;
        set => UpdateSettings(_settings with { HistoryEnabled = value });
    }

    private string PrimaryModifier => Text[OperatingSystem.IsMacOS() ? "CommandModifier" : "ControlModifier"];

    internal void SetSystemTheme(ThemeVariant theme)
    {
        _systemTheme = theme == ThemeVariant.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
        Theme = _systemTheme;
    }

    [RelayCommand]
    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        IsLoading = true;
        HasStartupError = false;
        try
        {
            var data = await Task.Run(async () =>
            {
                await _services.GetRequiredService<IAppInitializer>().InitializeAsync(cancellationToken).ConfigureAwait(false);
                var settings = await _services.GetRequiredService<ISettingsStore>().LoadAsync(cancellationToken).ConfigureAwait(false);
                var documents = await _services.GetRequiredService<IDocumentService>().ListAsync(cancellationToken).ConfigureAwait(false);
                var history = await _services.GetRequiredService<IQueryHistory>().ListAsync(cancellationToken).ConfigureAwait(false);
                var dictionaries = await _services.GetRequiredService<IDictionaryService>()
                    .GetDictionariesAsync(cancellationToken).ConfigureAwait(false);
                return (settings, documents, history, dictionaries);
            }, cancellationToken);
            _documents = data.documents;
            SetRecentQueries(data.history);
            _dictionaryReport = data.dictionaries;
            _settings = data.settings;
            RefreshSettings();
            IsReady = true;
            OnPropertyChanged(nameof(NoVisibleDocuments));
            await RefreshAnswerModelAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("Library initialization failed: {0}", exception.GetType().Name);
            HasStartupError = true;
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void OpenSettings()
    {
        if (IsReady && !_settingsOpen && !HasDocumentConfirmation)
        {
            CancelAnswer();
            _settingsOpen = true;
            OnPageNavigated();
            TrackAnswerWork(RefreshAnswerModelAsync(CancellationToken.None, allowRetry: true));
        }
    }

    [RelayCommand(CanExecute = nameof(ShowSettings))]
    private void GoBack()
    {
        if (ConfirmingClear)
        {
            ConfirmingClear = false;
        }
        else if (_settingsOpen)
        {
            _settingsOpen = false;
            OnPageNavigated();
        }
    }

    [RelayCommand]
    private void OpenStart()
    {
        _openDocumentId = null;
        OpenDocument = null;
        _settingsOpen = false;
        ConfirmingClear = false;
        ClearDocumentNotice();
        RefreshDocumentPage();
        OnPageNavigated();
    }

    [RelayCommand]
    private void DismissStatus() => StatusKey = null;

    [RelayCommand]
    private void SetLanguage(AppLanguage language) => UpdateSettings(_settings with { Language = language });

    [RelayCommand]
    private void SetTheme(AppTheme theme) => UpdateSettings(_settings with { Theme = theme });

    [RelayCommand]
    private void SetMode(SearchMode mode) => UpdateSettings(_settings with { DefaultMode = mode });

    [RelayCommand]
    private void SetSensitivity(SearchSensitivity sensitivity) =>
        UpdateSettings(_settings with { DefaultSensitivity = sensitivity });

    [RelayCommand]
    private void SetResults(string count) =>
        UpdateSettings(_settings with { MaxResults = int.Parse(count, CultureInfo.InvariantCulture) });

    [RelayCommand]
    private void AskClear() => ConfirmingClear = true;

    [RelayCommand]
    private void CancelClear() => ConfirmingClear = false;

    [RelayCommand]
    private async Task ClearHistoryAsync(CancellationToken cancellationToken)
    {
        if (!ConfirmingClear)
        {
            return;
        }

        ConfirmingClear = false;
        await _historyWork;
        await RunOperationAsync(async token =>
        {
            await Task.Run(() => _services.GetRequiredService<IQueryHistory>().ClearAsync(token), token);
            SetRecentQueries([]);
            _recordedQuery = null;
        }, "ClearFailed", cancellationToken);
    }

    [RelayCommand]
    private Task OpenDictionariesAsync(CancellationToken cancellationToken) => _dictionaryReport is { } report
        ? RunOperationAsync(token => _folderLauncher.OpenAsync(report.UserDirectory, token), "FolderFailed", cancellationToken)
        : Task.CompletedTask;

    internal void CancelPendingWork()
    {
        _shuttingDown = true;
        InitializeCommand.Cancel();
        ClearHistoryCommand.Cancel();
        OpenDictionariesCommand.Cancel();
        RequestDocumentCancellation();
        if (_semanticIndex is not null) _semanticIndex.RepairRequested -= OnRepairRequested;
        _semanticIndex = null;
        CancelSemanticIndexing();
        CancelSearch();
        CancelAnswer();
        CancelPreview();
        CopyPreviewCommand.Cancel();
        OpenSourceCommand.Cancel();
    }

    public async Task FinishPendingWorkAsync()
    {
        await Task.WhenAll(
            InitializeCommand.ExecutionTask ?? Task.CompletedTask,
            ClearHistoryCommand.ExecutionTask ?? Task.CompletedTask,
            OpenDictionariesCommand.ExecutionTask ?? Task.CompletedTask,
            _documentWork,
            _semanticWork,
            _searchWork,
            _answerWork,
            _historyWork,
            CopyPreviewCommand.ExecutionTask ?? Task.CompletedTask,
            OpenSourceCommand.ExecutionTask ?? Task.CompletedTask,
            _pendingSave);

        // A search can update the result selection before it completes.
        await Task.WhenAll(_previewWork.Append(_historyWork).Append(_semanticWork));
    }

    partial void OnFilterChanged(string value) => RefreshDocuments();

    private void UpdateSettings(AppSettings settings)
    {
        if (!IsReady || settings == _settings)
        {
            return;
        }

        bool disableAnswers = _settings.AnswersEnabled && !settings.AnswersEnabled;
        _settings = settings;
        RefreshSettings();
        _pendingSave = SaveAfterAsync(_pendingSave, settings);
        if (disableAnswers && _services.GetService<IAnswerService>() is { } answers)
        {
            TrackAnswerWork(RunOperationAsync(answers.UnloadAsync, "AnswerFailed", CancellationToken.None));
        }
    }

    private async Task SaveAfterAsync(Task previousSave, AppSettings settings)
    {
        await previousSave;
        await RunOperationAsync(token => Task.Run(
            () => _services.GetRequiredService<ISettingsStore>().SaveAsync(settings, token), token),
            "SaveFailed", CancellationToken.None);
    }

    private async Task RunOperationAsync(Func<CancellationToken, Task> operation, string errorKey,
        CancellationToken cancellationToken)
    {
        if (StatusKey == errorKey)
        {
            StatusKey = null;
        }

        try
        {
            await operation(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("{0}: {1}", errorKey, exception.GetType().Name);
            StatusKey = errorKey;
        }
    }

    private void RefreshSettings()
    {
        var language = _settings.Language == AppLanguage.System ? _systemLanguage : _settings.Language;
        if (IsRussian != (language == AppLanguage.Ru) || Shortcuts.Count == 0)
        {
            Text = new LocalizedText(language);
            RefreshLocalizedSettings();
            RefreshDocuments();
            RefreshDocumentNotice();
            OnPropertyChanged(nameof(CpuPromptText));
            RefreshConfirmation();
            RefreshIndexingDisplay();
            LocalizeSearchResults();
            OnPropertyChanged(nameof(IsRussian));
            OnPropertyChanged(nameof(IsEnglish));
            OnPropertyChanged(nameof(TenLabel));
            OnPropertyChanged(nameof(TwentyLabel));
            OnPropertyChanged(nameof(FiftyLabel));
            OnPropertyChanged(nameof(OpenShortcut));
            OnPropertyChanged(nameof(StatusMessage));
            NotifyPageChanged();
        }

        Theme = _settings.Theme switch
        {
            AppTheme.Dark => ThemeVariant.Dark,
            AppTheme.Light => ThemeVariant.Light,
            _ => _systemTheme
        };
        OnPropertyChanged(nameof(AnswerHeight));
        OnPropertyChanged(nameof(CpuBuild));
        OnPropertyChanged(nameof(CpuAsk));
        OnPropertyChanged(nameof(CpuNever));
        NotifySemanticProgress();
        OnPropertyChanged(nameof(IsLight));
        OnPropertyChanged(nameof(IsDark));
        OnPropertyChanged(nameof(IsSmart));
        OnPropertyChanged(nameof(IsExact));
        OnPropertyChanged(nameof(IsLow));
        OnPropertyChanged(nameof(IsMedium));
        OnPropertyChanged(nameof(IsHigh));
        OnPropertyChanged(nameof(IsTen));
        OnPropertyChanged(nameof(IsTwenty));
        OnPropertyChanged(nameof(IsFifty));
        OnPropertyChanged(nameof(HistoryEnabled));
        OnPropertyChanged(nameof(ShowHistory));
        if (!AnswersEnabled)
        {
            CancelAnswer();
        }
        NotifyAnswerPresentation();
    }

    private void RefreshLocalizedSettings()
    {
        var report = _dictionaryReport!;
        Dictionaries = report.Dictionaries.Select(item => new SettingsRow(item.FileName,
            Text.Format(item.IsBuiltIn ? "BuiltIn" : "UserDictionary", item.EntryCount))).ToArray();
        DictionaryWarnings = report.Warnings.Select(FormatWarning).ToArray();
        string modifier = PrimaryModifier;
        string alt = Text[OperatingSystem.IsMacOS() ? "OptionModifier" : "AltModifier"];
        string shift = Text[OperatingSystem.IsMacOS() ? "MacShiftModifier" : "ShiftModifier"];
        Shortcuts =
        [
            new(Text["ShortcutOpen"], OpenShortcut),
            new(Text["ShortcutSearch"], Text.Format("KeySearch", modifier)),
            new(Text["ShortcutResults"], Text["KeyResults"]),
            new(Text["ShortcutFragments"], Text.Format("KeyFragments", alt)),
            new(Text["ShortcutExplain"], Text.Format("KeyExplain", modifier)),
            new(Text["ShortcutMode"], Text.Format("KeyMode", modifier)),
            new(Text["ShortcutCopy"], Text.Format("KeyCopy", modifier, shift)),
            new(Text["ShortcutSource"], Text.Format("KeySource", modifier, shift)),
            new(Text["ShortcutSettings"], Text.Format("KeySettings", modifier)),
            new(Text["ShortcutEscape"], Text["KeyEscape"])
        ];
        OnPropertyChanged(nameof(Dictionaries));
        OnPropertyChanged(nameof(NoDictionaries));
        OnPropertyChanged(nameof(DictionaryWarnings));
        OnPropertyChanged(nameof(Shortcuts));
    }

    private string FormatWarning(DictionaryWarning warning)
    {
        string location = warning.EntryIndex is int index
            ? Text.Format("WarningEntry", warning.FileName, index + 1)
            : warning.FileName;
        string message = Text[warning.Code.ToString()];
        if (!string.IsNullOrEmpty(warning.Term))
        {
            message = Text.Format("WarningTerm", message, warning.Term);
        }

        return Text.Format("WarningDetails", location, message);
    }

    private void RefreshDocuments()
    {
        var today = _clock.GetLocalNow().Date;
        var localTimeZone = _clock.LocalTimeZone;
        string filter = Filter.Trim();
        var rows = _documents.OrderByDescending(item => item.Document.IndexedAtUtc ?? item.Document.LastWriteUtc)
            .ThenBy(item => item.Document.DocumentId)
            .Where(item => item.Document.DocumentId != _indexingRow?.Id &&
                item.Document.FileName.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Select(item => DocumentRow.Create(item, Text, today, localTimeZone));
        if (_indexingRow is { } indexing && indexing.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            rows = rows.Prepend(indexing);
        }

        VisibleDocuments = rows.ToArray();
        var document = _documents.FirstOrDefault(item => item.Document.DocumentId == _openDocumentId);
        OpenDocument = _indexingRow is { } pending && pending.Id == _openDocumentId ? pending :
            document is null ? null : DocumentRow.Create(document, Text, today, localTimeZone);
        OnPropertyChanged(nameof(VisibleDocuments));
        OnPropertyChanged(nameof(SelectedDocument));
        RefreshDocumentPage();
        OnPropertyChanged(nameof(NoVisibleDocuments));
        OnPropertyChanged(nameof(EmptyDocumentsText));
        OnPropertyChanged(nameof(RecentQueryRows));
    }

    private void OnPageNavigated()
    {
        DismissStatus();
        NotifyPageChanged();
    }

    private void NotifyPageChanged()
    {
        GoBackCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowSettings));
        OnPropertyChanged(nameof(ShowStart));
        OnPropertyChanged(nameof(ShowDocument));
        OnPropertyChanged(nameof(ToolbarTitle));
        OnPropertyChanged(nameof(SelectedDocument));
        OnPropertyChanged(nameof(ShowProgress));
        OnPropertyChanged(nameof(ShowCard));
        NotifySearchPresentation();
    }
}

public sealed record SettingsRow(string Label, string Detail);

public sealed record RecentQueryRow(QueryHistoryItem Item, string? ExactLabel, string DocumentName);
