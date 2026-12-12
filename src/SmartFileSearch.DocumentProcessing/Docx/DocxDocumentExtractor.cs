extern alias OpenXml;

using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Xml;
using OpenXml::DocumentFormat.OpenXml;
using OpenXml::DocumentFormat.OpenXml.Packaging;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.DocumentProcessing.FormatDetection;
using SmartFileSearch.DocumentProcessing.Text;

namespace SmartFileSearch.DocumentProcessing.Docx;

public sealed class DocxDocumentExtractor : IDocumentExtractor
{
    private const long MaxPartSize = 1L << 30;
    private const long MinPartSizeForRatioCheck = 1L << 20;
    private const long MaxCompressionRatio = 100;

    public DocumentFormat Format => DocumentFormat.Docx;

    public bool CanHandle(string path, ReadOnlySpan<byte> header) =>
        !DocumentFormatDetector.HasPdfSignature(path, header) &&
        (DocumentFormatDetector.HasZipSignature(header) || IsDocxPath(path));

    public async Task<ExtractedDocument> ExtractAsync(string path, IProgress<IndexingProgress>? progress,
        CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            4096, FileOptions.Asynchronous);
        WordprocessingDocument? package = null;
        try
        {
            byte[] header = new byte[8];
            int count = await stream.ReadAtLeastAsync(header, header.Length, false, cancellationToken)
                .ConfigureAwait(false);
            if (DocumentFormatDetector.HasCompoundFileSignature(header.AsSpan(0, count)))
            {
                throw IsDocxPath(path)
                    ? new DocumentProcessingException(DocumentErrorCode.PasswordProtected, $"DOCX requires a password: '{path}'.")
                    : new DocumentProcessingException(DocumentErrorCode.UnsupportedFormat, $"Unsupported document format: '{path}'.");
            }

            stream.Position = 0;
            ValidateParts(stream, cancellationToken);
            stream.Position = 0;
            package = WordprocessingDocument.Open(stream, false);
            var main = package.MainDocumentPart ?? throw new InvalidDataException("Missing Word main part.");
            var styles = new DocxParagraphStyles(main.StyleDefinitionsPart?.Styles);
            var numbering = new DocxNumbering(main.NumberingDefinitionsPart?.Numbering);
            var properties = package.PackageProperties;
            var metadata = new DocumentMetadata(properties.Title, properties.Creator,
                AsUtc(properties.Created), AsUtc(properties.Modified));
            long length = stream.Length;
            progress?.Report(new IndexingProgress(IndexingStage.Extracting, 0, length));
            var opened = package;
            return new ExtractedDocument(metadata,
                token => ReadBlocksAsync(main, styles, numbering, path, length, progress, token),
                disposeAsync: async () =>
                {
                    try { opened.Dispose(); }
                    finally { await stream.DisposeAsync().ConfigureAwait(false); }
                });
        }
        catch (Exception exception)
        {
            try { package?.Dispose(); }
            finally { await stream.DisposeAsync().ConfigureAwait(false); }
            if (IsInvalidPackage(exception)) throw Corrupted(path, exception);
            throw;
        }
    }

    private static async IAsyncEnumerable<Block> ReadBlocksAsync(MainDocumentPart main, DocxParagraphStyles styles,
        DocxNumbering numbering, string path, long length, IProgress<IndexingProgress>? progress,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var blocks = new CanonicalBlocks();
        int ordinal = 0;
        var reader = new DocxBodyReader(styles, numbering);
        using var source = reader.Read(main, cancellationToken).GetEnumerator();
        await Task.CompletedTask.ConfigureAwait(false);
        while (MoveNext(source, path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = source.Current;
            yield return blocks.Add(block.Kind, block.Text, paragraphIndex: ordinal++, headingLevel: block.Heading);
        }

        if (ordinal == 0)
        {
            throw TextSource.Empty(path);
        }

        progress?.Report(new IndexingProgress(IndexingStage.Extracting, length, length));
    }

    private static bool MoveNext(IEnumerator<DocxBodyReader.Content> source, string path)
    {
        try { return source.MoveNext(); }
        catch (Exception exception) when (IsInvalidPackage(exception)) { throw Corrupted(path, exception); }
    }

    private static void ValidateParts(Stream stream, CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Length > MaxPartSize ||
                (entry.Length >= MinPartSizeForRatioCheck &&
                    entry.CompressedLength < (entry.Length + MaxCompressionRatio - 1) / MaxCompressionRatio))
            {
                throw new InvalidDataException($"DOCX part exceeds the expansion limit: '{entry.FullName}'.");
            }
        }
    }

    private static bool IsDocxPath(string path) => Path.GetExtension(path).Equals(".docx", StringComparison.OrdinalIgnoreCase);

    private static DateTimeOffset? AsUtc(DateTime? value) =>
        value is { } date ? new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc)) : null;

    private static bool IsInvalidPackage(Exception exception) =>
        exception is InvalidDataException or OpenXmlPackageException or XmlException or FormatException or ArgumentException;

    private static DocumentProcessingException Corrupted(string path, Exception exception) =>
        new(DocumentErrorCode.CorruptedDocument, $"Unreadable DOCX '{path}': {exception.Message}", exception);
}
