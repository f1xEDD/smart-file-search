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
        string extension = Path.GetExtension(path).ToLowerInvariant();
        DocumentFormat? textFormat = GetTextFormat(extension);
        DocumentFormat? damagedFormat = extension switch
        {
            ".docx" => DocumentFormat.Docx,
            ".pdf" => DocumentFormat.Pdf,
            _ => null
        };

        if (header.StartsWith("%PDF-"u8))
        {
            return DocumentFormat.Pdf;
        }

        int sampleLength = textFormat.HasValue ? TextSampleLength : PdfHeaderLength;
        if (HasZipSignature(header) || HasUtf16Bom(header) || header.Length >= sampleLength)
        {
            return DetectSample(header[..Math.Min(header.Length, sampleLength)], null);
        }

        // The caller may have read only the minimum header. Extend the sample without reading the whole file.
        Span<byte> sample = stackalloc byte[sampleLength];
        using var source = File.OpenRead(path);
        int bytesRead = source.ReadAtLeast(sample, sampleLength, throwOnEndOfStream: false);
        return DetectSample(sample[..bytesRead], source);

        DocumentFormat? DetectSample(ReadOnlySpan<byte> actual, Stream? stream)
        {
            bool hasNul = actual.Contains((byte)0);
            bool hasUtf16Bom = HasUtf16Bom(actual);
            if (hasUtf16Bom || HasUtf8Bom(actual))
            {
                return (hasUtf16Bom || !hasNul ? textFormat : null) ?? damagedFormat;
            }

            if (HasZipSignature(actual))
            {
                using FileStream? opened = stream is null ? File.OpenRead(path) : null;
                Stream archive = stream ?? opened!;
                archive.Position = 0;
                return IsWordArchive(archive) switch
                {
                    true => DocumentFormat.Docx,
                    false => null,
                    null => damagedFormat
                };
            }

            if (ContainsPdfMarker(actual, atStartOnly: textFormat.HasValue && !hasNul))
            {
                return DocumentFormat.Pdf;
            }

            return hasNul ? damagedFormat : textFormat ?? damagedFormat;
        }
    }

    internal static bool HasPdfSignature(string path, ReadOnlySpan<byte> header)
    {
        ReadOnlySpan<byte> sample = header[..Math.Min(header.Length, TextSampleLength)];
        return !HasUtf8Bom(sample) && !HasUtf16Bom(sample) && !HasZipSignature(sample) &&
            ContainsPdfMarker(sample, atStartOnly: GetTextFormat(Path.GetExtension(path).ToLowerInvariant()).HasValue &&
                !sample.Contains((byte)0));
    }

    private static DocumentFormat? GetTextFormat(string extension) => extension switch
    {
        ".txt" or ".text" or ".log" => DocumentFormat.Txt,
        ".md" or ".markdown" => DocumentFormat.Markdown,
        _ => null
    };

    private static bool HasUtf8Bom(ReadOnlySpan<byte> header) => header.StartsWith<byte>([0xEF, 0xBB, 0xBF]);

    private static bool HasUtf16Bom(ReadOnlySpan<byte> header) =>
        header.StartsWith<byte>([0xFF, 0xFE]) || header.StartsWith<byte>([0xFE, 0xFF]);

    private static bool ContainsPdfMarker(ReadOnlySpan<byte> header, bool atStartOnly) =>
        atStartOnly ? header.StartsWith("%PDF-"u8) :
            header[..Math.Min(header.Length, PdfHeaderLength)].IndexOf("%PDF-"u8) >= 0;

    private static bool HasZipSignature(ReadOnlySpan<byte> header) =>
        header.StartsWith("PK\x03\x04"u8) || header.StartsWith("PK\x05\x06"u8) ||
        header.StartsWith("PK\x07\x08"u8);

    private static bool? IsWordArchive(Stream stream)
    {
        try
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            return archive.GetEntry("[Content_Types].xml") is not null &&
                archive.GetEntry("word/document.xml") is not null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }
}
