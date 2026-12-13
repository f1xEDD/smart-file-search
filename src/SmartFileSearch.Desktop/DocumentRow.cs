using CommunityToolkit.Mvvm.ComponentModel;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Desktop.Resources;
using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Desktop;

public sealed partial class DocumentRow(Guid id, string name, FileFormat? format, string avatar, string subtitle,
    string timestamp, DocumentListItem? item = null) : ObservableObject
{
    public Guid Id { get; } = id;
    public string Name { get; } = name;
    public string Avatar { get; } = avatar;
    public string Timestamp { get; } = timestamp;
    public DocumentListItem? Item { get; } = item;
    public bool IsPdf => format == FileFormat.Pdf;
    public bool IsDocx => format == FileFormat.Docx;
    public bool IsMarkdown => format == FileFormat.Markdown;
    public bool IsReady => Item is { SourceExists: true, Document.IndexState: IndexState.Ready };
    public bool HasWarning => Item is { SourceExists: false } ||
        Item?.Document.IndexState is IndexState.Stale or IndexState.Failed;

    [ObservableProperty]
    public partial string Subtitle { get; set; } = subtitle;

    internal static DocumentRow Create(DocumentListItem item, LocalizedText text, DateTime today, TimeZoneInfo localTimeZone)
    {
        var document = item.Document;
        string avatar = FormatAvatar(document.Format, text);
        string subtitle = !item.SourceExists ? text["Missing"] : document.IndexState switch
        {
            IndexState.Ready when document.Metadata.PageCount is int pages => text.Format("ReadyPages", pages),
            IndexState.Ready => text.Format("ReadySize", FormatSize(document.SizeBytes, text)),
            IndexState.Stale => text["Stale"],
            IndexState.Failed => text["Failed"],
            IndexState.Building => text["Building"],
            IndexState.Cancelled => text["Cancelled"],
            _ => text["NotIndexed"]
        };
        var time = TimeZoneInfo.ConvertTime(document.IndexedAtUtc ?? document.LastWriteUtc, localTimeZone);
        string timestamp = time.Date == today ? time.ToString(text["TodayTimePattern"], text.Culture)
            : time.Date == today.AddDays(-1) ? text["Yesterday"]
            : time.ToString(text["OlderDatePattern"], text.Culture);
        return new DocumentRow(document.DocumentId, document.FileName, document.Format, avatar, subtitle, timestamp, item);
    }

    internal static string FormatAvatar(FileFormat? format, LocalizedText text) => format switch
    {
        FileFormat.Pdf => text["Pdf"],
        FileFormat.Docx => text["Docx"],
        FileFormat.Markdown => text["Markdown"],
        FileFormat.Txt => text["Txt"],
        _ => text["DocumentGlyph"]
    };

    internal static string FormatSize(long bytes, LocalizedText text) => bytes switch
    {
        >= 1L << 30 => text.Format("GiB", bytes / (double)(1L << 30)),
        >= 1L << 20 => text.Format("MiB", bytes / (double)(1L << 20)),
        >= 1L << 10 => text.Format("KiB", bytes / (double)(1L << 10)),
        _ => text.Format("Bytes", bytes)
    };
}
