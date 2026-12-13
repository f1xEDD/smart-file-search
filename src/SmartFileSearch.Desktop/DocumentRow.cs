using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Desktop.Resources;
using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Desktop;

public sealed record DocumentRow(DocumentListItem Item, string Avatar, string Subtitle, string Timestamp)
{
    public Guid Id => Item.Document.DocumentId;
    public string Name => Item.Document.FileName;
    public bool IsPdf => Item.Document.Format == FileFormat.Pdf;
    public bool IsDocx => Item.Document.Format == FileFormat.Docx;
    public bool IsMarkdown => Item.Document.Format == FileFormat.Markdown;
    public bool IsReady => Item.SourceExists && Item.Document.IndexState == IndexState.Ready;
    public bool HasWarning => !Item.SourceExists || Item.Document.IndexState is IndexState.Stale or IndexState.Failed;

    internal static DocumentRow Create(DocumentListItem item, LocalizedText text, DateTime today, TimeZoneInfo localTimeZone)
    {
        var document = item.Document;
        string avatar = document.Format switch
        {
            FileFormat.Pdf => text["Pdf"],
            FileFormat.Docx => text["Docx"],
            FileFormat.Markdown => text["Markdown"],
            _ => text["Txt"]
        };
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
        return new DocumentRow(item, avatar, subtitle, timestamp);
    }

    private static string FormatSize(long bytes, LocalizedText text) => bytes switch
    {
        >= 1L << 30 => text.Format("GiB", bytes / (double)(1L << 30)),
        >= 1L << 20 => text.Format("MiB", bytes / (double)(1L << 20)),
        >= 1L << 10 => text.Format("KiB", bytes / (double)(1L << 10)),
        _ => text.Format("Bytes", bytes)
    };
}
