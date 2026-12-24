using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Application.Settings;

public enum AppLanguage { System, Ru, En }

public enum CpuIndexing { Ask, Build, Never }

public enum AnswerLength { Detailed, Brief }

public enum AppTheme { System, Light, Dark }

public sealed record AppSettings(
    AppLanguage Language = AppLanguage.System,
    AppTheme Theme = AppTheme.System,
    SearchMode DefaultMode = SearchMode.Smart,
    SearchSensitivity DefaultSensitivity = SearchSensitivity.Medium,
    int MaxResults = 20,
    bool HistoryEnabled = true,
    bool AnswersEnabled = true,
    int AnswerMaxThreads = 0,
    AnswerLength AnswerLength = AnswerLength.Detailed,
    CpuIndexing CpuIndexing = CpuIndexing.Ask,
    int AnswerHeight = 184);

public interface ISettingsStore
{
    event EventHandler<AppSettings>? Changed;

    Task<AppSettings> LoadAsync(CancellationToken cancellationToken);

    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken);
}
