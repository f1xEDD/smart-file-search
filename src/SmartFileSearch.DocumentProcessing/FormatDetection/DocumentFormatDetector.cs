using System.IO.Compression;
using SmartFileSearch.Core.Documents;

namespace SmartFileSearch.DocumentProcessing.FormatDetection;

/// <summary>Recognizes supported file formats from a header and, when necessary, the source file.</summary>
public sealed class DocumentFormatDetector : IDocumentFormatDetector
{
    private const int PdfHeaderLength = 1024;
    private const int TextSampleLength = 8 * 1024;

    public DocumentFormat? Detect(string path, ReadOnlySpan<byte> header)
    {
        if (HasZipSignature(header))
        {
            return IsWordArchive(path) ? DocumentFormat.Docx : null;
        }

        if (ContainsPdfMarker(header))
        {
            return DocumentFormat.Pdf;
        }

        DocumentFormat? textFormat = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".txt" or ".text" or ".log" => DocumentFormat.Txt,
            ".md" or ".markdown" => DocumentFormat.Markdown,
            _ => null
        };

        int sampleLength = textFormat.HasValue ? TextSampleLength : PdfHeaderLength;
        if (header.Length >= sampleLength)
        {
            return textFormat.HasValue && !header[..TextSampleLength].Contains((byte)0) ? textFormat : null;
        }

        // The caller may have read only the minimum header. Extend the sample without reading the whole file.
        Span<byte> sample = stackalloc byte[sampleLength];
        using var source = File.OpenRead(path);
        int bytesRead = source.ReadAtLeast(sample, sampleLength, throwOnEndOfStream: false);
        ReadOnlySpan<byte> actual = sample[..bytesRead];
        if (HasZipSignature(actual))
        {
            source.Position = 0;
            return IsWordArchive(source) ? DocumentFormat.Docx : null;
        }

        if (ContainsPdfMarker(actual))
        {
            return DocumentFormat.Pdf;
        }

        return textFormat.HasValue && !actual.Contains((byte)0) ? textFormat : null;
    }

    internal static bool HasPdfSignature(ReadOnlySpan<byte> header) =>
        !HasZipSignature(header) && ContainsPdfMarker(header);

    private static bool ContainsPdfMarker(ReadOnlySpan<byte> header) =>
        header[..Math.Min(header.Length, PdfHeaderLength)].IndexOf("%PDF-"u8) >= 0;

    private static bool HasZipSignature(ReadOnlySpan<byte> header) =>
        header.StartsWith("PK\x03\x04"u8) || header.StartsWith("PK\x05\x06"u8) ||
        header.StartsWith("PK\x07\x08"u8);

    private static bool IsWordArchive(string path)
    {
        using var stream = File.OpenRead(path);
        return IsWordArchive(stream);
    }

    private static bool IsWordArchive(Stream stream)
    {
        try
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            return archive.GetEntry("[Content_Types].xml") is not null &&
                archive.GetEntry("word/document.xml") is not null;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
}
