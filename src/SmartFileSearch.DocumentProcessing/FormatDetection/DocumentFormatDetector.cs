using System.IO.Compression;
using SmartFileSearch.Core.Documents;

namespace SmartFileSearch.DocumentProcessing.FormatDetection;

/// <summary>Recognizes supported file formats from a header and, when necessary, the source file.</summary>
public sealed class DocumentFormatDetector : IDocumentFormatDetector
{
    private const int PdfHeaderLength = 1024;
    private const int TextSampleLength = 8 * 1024;

    public DocumentFormat? Detect(string path, ReadOnlySpan<byte> header) => Detect(path, path, header);

    /// <summary>Uses the library filename for format hints and opens the checked source if more bytes are needed.</summary>
    public DocumentFormat? Detect(string path, string localPath, ReadOnlySpan<byte> header)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        DocumentFormat? textFormat = GetTextFormat(extension);
        DocumentFormat? damagedFormat = GetBinaryFormat(extension);

        if (header.StartsWith("%PDF-"u8))
        {
            return DocumentFormat.Pdf;
        }

        if (HasCompoundFileSignature(header))
        {
            return extension == ".docx" ? DocumentFormat.Docx : null;
        }

        int sampleLength = textFormat.HasValue ? TextSampleLength : PdfHeaderLength;
        if (HasZipSignature(header) || HasWideTextBom(header) || header.Length >= sampleLength)
        {
            return DetectSample(header[..Math.Min(header.Length, sampleLength)], null);
        }

        // The caller may have read only the minimum header. Extend the sample without reading the whole file.
        Span<byte> sample = stackalloc byte[sampleLength];
        using var source = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        int bytesRead = source.ReadAtLeast(sample, sampleLength, throwOnEndOfStream: false);
        return DetectSample(sample[..bytesRead], source);

        DocumentFormat? DetectSample(ReadOnlySpan<byte> actual, Stream? stream)
        {
            bool hasNul = HasNonPaddingNul(actual);
            bool hasWideTextBom = HasWideTextBom(actual);
            if (hasWideTextBom || HasUtf8Bom(actual))
            {
                return (hasWideTextBom || !hasNul ? textFormat : null) ?? damagedFormat;
            }

            if (HasCompoundFileSignature(actual))
            {
                return extension == ".docx" ? DocumentFormat.Docx : null;
            }

            if (HasZipSignature(actual))
            {
                using FileStream? opened = stream is null
                    ? new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
                    : null;
                Stream archive = stream ?? opened!;
                archive.Position = 0;
                return IsWordArchive(archive) switch
                {
                    true => DocumentFormat.Docx,
                    false => extension == ".docx" ? DocumentFormat.Docx : null,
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
        return !HasUtf8Bom(sample) && !HasWideTextBom(sample) && !HasZipSignature(sample) &&
            !HasCompoundFileSignature(sample) &&
            ContainsPdfMarker(sample, atStartOnly: GetTextFormat(Path.GetExtension(path).ToLowerInvariant()).HasValue &&
                !HasNonPaddingNul(sample));
    }

    public static bool SupportsExtension(string extension)
    {
        extension = extension.ToLowerInvariant();
        return GetBinaryFormat(extension).HasValue || GetTextFormat(extension).HasValue;
    }

    private static DocumentFormat? GetBinaryFormat(string extension) => extension switch
    {
        ".docx" => DocumentFormat.Docx,
        ".pdf" => DocumentFormat.Pdf,
        _ => null
    };

    private static DocumentFormat? GetTextFormat(string extension) => extension switch
    {
        ".txt" or ".text" or ".log" => DocumentFormat.Txt,
        ".md" or ".markdown" => DocumentFormat.Markdown,
        _ => null
    };

    internal static bool IsTextCandidate(string path, ReadOnlySpan<byte> header, DocumentFormat format) =>
        GetTextFormat(Path.GetExtension(path).ToLowerInvariant()) == format &&
        !HasZipSignature(header) && !HasCompoundFileSignature(header) && !HasPdfSignature(path, header) &&
        (HasWideTextBom(header) || !HasNonPaddingNul(header[..Math.Min(header.Length, TextSampleLength)]));

    private static bool HasNonPaddingNul(ReadOnlySpan<byte> sample)
    {
        int end = sample.Length;
        while (end > 0 && sample[end - 1] is 0 or 0x1A)
        {
            end--;
        }

        // A full sample can end at an interior NUL. Keep the existing check for a single ambiguous byte.
        return (end == 0 || (sample.Length == TextSampleLength && end == sample.Length - 1) ? sample : sample[..end])
            .Contains((byte)0);
    }

    private static bool HasUtf8Bom(ReadOnlySpan<byte> header) => header.StartsWith<byte>([0xEF, 0xBB, 0xBF]);

    private static bool HasWideTextBom(ReadOnlySpan<byte> header) =>
        header.StartsWith<byte>([0xFF, 0xFE]) || header.StartsWith<byte>([0xFE, 0xFF]) ||
        header.StartsWith<byte>([0x00, 0x00, 0xFE, 0xFF]);

    internal static bool HasCompoundFileSignature(ReadOnlySpan<byte> header) =>
        header.StartsWith<byte>([0xD0, 0xCF, 0x11, 0xE0]);

    private static bool ContainsPdfMarker(ReadOnlySpan<byte> header, bool atStartOnly) =>
        atStartOnly ? header.StartsWith("%PDF-"u8) :
            header[..Math.Min(header.Length, PdfHeaderLength)].IndexOf("%PDF-"u8) >= 0;

    internal static bool HasZipSignature(ReadOnlySpan<byte> header) =>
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
