extern alias OpenXml;

using System.IO.Compression;
using System.IO.Packaging;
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
    internal Action<string, BlockKind, int?, PreviewStyle?>? Preview { get; init; }

    private const long MaxPartSize = 1L << 30;
    private const long MaxPackageSize = 2L << 30;
    private const int MaxEntryCount = 10_000;
    private const long MinPartSizeForRatioCheck = 1L << 20;
    private const long MaxCompressionRatio = 100;
    private const int MaxXmlDepth = 128;
    private const int MaxMetadataPartCharacters = 16 * 1024 * 1024;
    internal const long MaxRelationshipBytes = 64L * 1024 * 1024;
    private const string CorePropertiesRelationship = "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties";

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
        Package? container = null;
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
            await ValidateArchiveAsync(stream, MaxPackageSize, cancellationToken).ConfigureAwait(false);
            stream.Position = 0;
            container = Package.Open(stream, FileMode.Open, FileAccess.Read);
            package = WordprocessingDocument.Open(container);
            var main = package.MainDocumentPart ?? throw new InvalidDataException("Missing Word main part.");
            await ValidateXmlPartAsync(main, (int)MaxPartSize, cancellationToken).ConfigureAwait(false);
            var stylesPart = main.StyleDefinitionsPart;
            var numberingPart = main.NumberingDefinitionsPart;
            await ValidateXmlPartAsync(stylesPart, MaxMetadataPartCharacters, cancellationToken).ConfigureAwait(false);
            await ValidateXmlPartAsync(numberingPart, MaxMetadataPartCharacters, cancellationToken).ConfigureAwait(false);
            foreach (var relationship in container.GetRelationshipsByType(CorePropertiesRelationship))
            {
                if (relationship.TargetMode == TargetMode.Internal)
                {
                    var uri = PackUriHelper.ResolvePartUri(relationship.SourceUri, relationship.TargetUri);
                    await using var core = container.GetPart(uri).GetStream(FileMode.Open, FileAccess.Read);
                    await ReadXmlAsync(core, MaxMetadataPartCharacters, cancellationToken).ConfigureAwait(false);
                }
            }

            var styles = new DocxParagraphStyles(stylesPart?.Styles);
            var numbering = new DocxNumbering(numberingPart?.Numbering);
            var properties = package.PackageProperties;
            var metadata = new DocumentMetadata(properties.Title, properties.Creator,
                AsUtc(properties.Created), AsUtc(properties.Modified));
            long length = stream.Length;
            progress?.Report(new IndexingProgress(IndexingStage.Extracting, 0, length));
            var opened = package;
            var openedContainer = container;
            return new ExtractedDocument(metadata,
                token => ReadBlocksAsync(main, styles, numbering, path, length, progress, token),
                disposeAsync: async () =>
                {
                    try { opened.Dispose(); }
                    finally
                    {
                        try { openedContainer.Close(); }
                        finally { await stream.DisposeAsync().ConfigureAwait(false); }
                    }
                });
        }
        catch (Exception exception)
        {
            try { package?.Dispose(); }
            finally
            {
                try { container?.Close(); }
                finally { await stream.DisposeAsync().ConfigureAwait(false); }
            }
            if (IsInvalidPackage(exception)) throw Corrupted(path, exception);
            throw;
        }
    }

    private async IAsyncEnumerable<Block> ReadBlocksAsync(MainDocumentPart main, DocxParagraphStyles styles,
        DocxNumbering numbering, string path, long length, IProgress<IndexingProgress>? progress,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var blocks = new CanonicalBlocks();
        int ordinal = 0;
        var reader = new DocxBodyReader(styles, numbering, Preview is not null);
        using var source = reader.Read(main, cancellationToken).GetEnumerator();
        await Task.CompletedTask.ConfigureAwait(false);
        while (MoveNext(source, path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = source.Current;
            Preview?.Invoke(block.Text, block.Kind, block.Heading, block.Style);
            if (block.Text.Length == 0) continue;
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

    internal static async Task ValidateArchiveAsync(Stream stream, long maxPackageSize, CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count > MaxEntryCount)
        {
            throw new InvalidDataException("The DOCX package exceeds the entry limit.");
        }

        long remaining = maxPackageSize;
        long relationshipBytes = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Length > MaxPartSize ||
                (entry.Length >= MinPartSizeForRatioCheck &&
                    entry.CompressedLength < (entry.Length + MaxCompressionRatio - 1) / MaxCompressionRatio))
            {
                throw new InvalidDataException("A DOCX part exceeds the expansion limit.");
            }
            if (entry.Length > remaining)
            {
                throw new InvalidDataException("The DOCX package exceeds the total expansion limit.");
            }
            remaining -= entry.Length;

            // The packaging layer reads reachable relationships while opening the document.
            if (entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
            {
                if (entry.Length > MaxMetadataPartCharacters)
                {
                    throw new InvalidDataException("A DOCX relationship part exceeds the size limit.");
                }
                relationshipBytes += entry.Length;
                if (relationshipBytes > MaxRelationshipBytes)
                {
                    throw new InvalidDataException("DOCX relationship parts exceed the total size limit.");
                }
            }
        }

        var manifest = archive.GetEntry("[Content_Types].xml") ?? throw new InvalidDataException("Missing DOCX content types.");
        await using var contentTypes = manifest.Open();
        await ReadXmlAsync(contentTypes, MaxMetadataPartCharacters, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ValidateXmlPartAsync(OpenXmlPart? part, int characterLimit, CancellationToken cancellationToken)
    {
        if (part is null)
        {
            return;
        }

        await using var content = part.GetStream(FileMode.Open, FileAccess.Read);
        await ReadXmlAsync(content, characterLimit, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ReadXmlAsync(Stream part, int characterLimit,
        CancellationToken cancellationToken)
    {
        var settings = new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = characterLimit,
        };
        // Validate package XML without resolving any relationships or loading a DOM.
        using var reader = XmlReader.Create(part, settings);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.Depth > MaxXmlDepth)
            {
                throw new InvalidDataException("A DOCX XML part exceeds the nesting limit.");
            }
        }
    }

    private static bool IsDocxPath(string path) => Path.GetExtension(path).Equals(".docx", StringComparison.OrdinalIgnoreCase);

    private static DateTimeOffset? AsUtc(DateTime? value) =>
        value is { } date ? new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc)) : null;

    private static bool IsInvalidPackage(Exception exception) =>
        exception is InvalidDataException or FileFormatException or OpenXmlPackageException or XmlException or FormatException
            or ArgumentException or NotSupportedException ||
        exception is InvalidOperationException &&
        (exception.TargetSite?.DeclaringType?.Assembly == typeof(OpenXmlPart).Assembly ||
         exception.TargetSite?.DeclaringType?.Assembly == typeof(WordprocessingDocument).Assembly ||
         exception.TargetSite?.DeclaringType?.Assembly == typeof(Package).Assembly);

    private static DocumentProcessingException Corrupted(string path, Exception exception) =>
        new(DocumentErrorCode.CorruptedDocument, $"Unreadable DOCX '{path}'.", exception);
}
