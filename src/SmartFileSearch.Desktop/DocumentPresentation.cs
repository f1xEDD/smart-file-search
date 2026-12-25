using System.Collections.Immutable;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Desktop.Resources;
using Progress = SmartFileSearch.Application.Indexing.IndexingProgress;

namespace SmartFileSearch.Desktop;

public sealed record DocumentCard(string Path, IReadOnlyList<SettingsRow> Details, string? Warning, bool CanReindex,
    bool ShowWarningAction);

public sealed record DocumentNotice(string Title, string Description, string? Action, bool IsError);

public sealed record DocumentConfirmation(string Title, string Description, string Action, string Reject);

public sealed record IndexingDisplay(string Stage, string? Counter, string? Pages, string Percent, string Time,
    double Fraction, IReadOnlyList<StageSegment> Segments, string? Warning)
{
    internal static IndexingDisplay Create(Progress progress, int? pages, TimeSpan elapsed, LocalizedText text)
    {
        double fraction = Math.Clamp(progress.Fraction, 0, 1);
        string? counter = progress.Unit switch
        {
            IndexingUnit.Bytes => progress.TotalUnits is long total
                ? text.Format("CounterTotal", DocumentRow.FormatSize(progress.ProcessedUnits, text), DocumentRow.FormatSize(total, text))
                : DocumentRow.FormatSize(progress.ProcessedUnits, text),
            IndexingUnit.Pages => Count("CounterPages", progress, text),
            IndexingUnit.Fragments => Count("CounterFragments", progress, text),
            _ => null
        };
        string time = text.Format("Elapsed", FormatTime(elapsed, text));
        if (elapsed >= TimeSpan.FromSeconds(5) && fraction >= 0.05)
        {
            var remaining = elapsed * (1 / fraction - 1);
            time = text.Format("ElapsedRemaining", time, FormatTime(remaining, text));
        }

        var segments = Enum.GetValues<IndexingStage>()
            .Select(stage => new StageSegment(text[$"Stage{stage}"], stage <= progress.Stage, stage == progress.Stage)).ToArray();
        return new(text[$"Stage{progress.Stage}"], counter, pages is int count ? text.Format("PageCount", count) : null,
            text.Format("Percentage", fraction), time, fraction, segments, DocumentPresentation.FormatWarnings(progress.Warnings, text));
    }

    private static string Count(string key, Progress progress, LocalizedText text) =>
        progress.TotalUnits is long total
            ? text.Format(key + "Total", progress.ProcessedUnits, total)
            : text.Format(key, progress.ProcessedUnits);

    private static string FormatTime(TimeSpan time, LocalizedText text) =>
        text.Format("Duration", (long)time.TotalMinutes, time.Seconds);
}

public sealed record StageSegment(string Label, bool IsReached, bool IsCurrent);

internal static class DocumentPresentation
{
    internal static DocumentNotice Notice(string key, long? requiredBytes, LocalizedText text)
    {
        string description = key == nameof(DocumentErrorCode.InsufficientDiskSpace) && requiredBytes is long bytes
            ? text.Format("InsufficientDiskSpaceWithSize", DocumentRow.FormatSize(bytes, text))
            : text[key + "Text"];
        string? action = key switch
        {
            nameof(DocumentErrorCode.UnsupportedFormat) or nameof(DocumentErrorCode.SourceUnavailable) => text["ChooseFile"],
            nameof(DocumentErrorCode.CorruptedIndex) or nameof(DocumentErrorCode.FileChangedDuringIndexing) => text["Reindex"],
            nameof(DocumentErrorCode.InsufficientDiskSpace) or nameof(DocumentErrorCode.IndexStorageFailed) => text["Retry"],
            _ => null
        };
        return new(text[key + "Title"], description, action, key is not ("OpenCancelled" or "AlreadyIndexing" or "DropUnavailable"));
    }

    internal static string? FormatWarnings(ImmutableArray<ExtractionWarning> warnings, LocalizedText text)
    {
        if (warnings.IsDefaultOrEmpty)
        {
            return null;
        }

        var messages = warnings.Select(warning => warning.Code switch
        {
            ExtractionWarningCode.PartiallyScanned => text.Format("PartialScan",
                string.Join(text["ListSeparator"], warning.Pages.Select(page => page.ToString("N0", text.Culture)))),
            ExtractionWarningCode.LargeDocument => text["LargeDocumentWarning"],
            _ => throw new ArgumentOutOfRangeException(nameof(warnings))
        });
        return string.Join(Environment.NewLine, messages);
    }
}
