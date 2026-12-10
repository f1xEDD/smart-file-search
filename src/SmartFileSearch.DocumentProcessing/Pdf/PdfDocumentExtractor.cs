using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.DocumentProcessing.FormatDetection;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;

namespace SmartFileSearch.DocumentProcessing.Pdf;

/// <summary>Streams the textual structure and page coordinates of a PDF.</summary>
public sealed class PdfDocumentExtractor : IDocumentExtractor
{
    private const long LargeDocumentBytes = 500L * 1024 * 1024;
    private const int MinimumTextCharacters = 20;

    public DocumentFormat Format => DocumentFormat.Pdf;

    public bool CanHandle(string path, ReadOnlySpan<byte> header) => DocumentFormatDetector.HasPdfSignature(header);

    public Task<ExtractedDocument> ExtractAsync(
        string path, IProgress<IndexingProgress>? progress, CancellationToken cancellationToken) =>
        Task.Run(() => Open(path, progress, cancellationToken), cancellationToken);

    private static ExtractedDocument Open(
        string path, IProgress<IndexingProgress>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stream = File.OpenRead(path);
        PdfDocument? pdf = null;
        try
        {
            // The path overload reads the entire file. The seekable stream overload leaves it open.
            pdf = ReadPdf(() => PdfDocument.Open(stream));
            if (pdf.IsEncrypted)
            {
                throw new DocumentProcessingException(DocumentErrorCode.PasswordProtected, "The PDF is encrypted.");
            }

            var metadata = new DocumentMetadata(pdf.Information.Title, pdf.Information.Author,
                pdf.Information.GetCreatedDateTimeOffset(), pdf.Information.GetModifiedDateTimeOffset(), pdf.NumberOfPages);
            var warnings = ImmutableArray.CreateBuilder<ExtractionWarning>();
            if (stream.Length > LargeDocumentBytes)
            {
                warnings.Add(new ExtractionWarning(ExtractionWarningCode.LargeDocument, [], stream.Length));
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new ExtractedDocument(metadata,
                token => ReadBlocksAsync(pdf, warnings, progress, token), warnings.ToImmutable,
                () =>
                {
                    try
                    {
                        pdf.Dispose();
                    }
                    finally
                    {
                        stream.Dispose();
                    }

                    return ValueTask.CompletedTask;
                });
        }
        catch
        {
            try
            {
                pdf?.Dispose();
            }
            finally
            {
                stream.Dispose();
            }

            throw;
        }
    }

    private static async IAsyncEnumerable<Block> ReadBlocksAsync(PdfDocument pdf,
        ImmutableArray<ExtractionWarning>.Builder warnings, IProgress<IndexingProgress>? progress,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        PdfOutline outline = await Task.Run(() =>
        {
            CheckTextLayer(pdf, cancellationToken);
            return ReadPdf(() => new PdfOutline(pdf));
        }, cancellationToken).ConfigureAwait(false);

        var textlessPages = ImmutableArray.CreateBuilder<int>();
        long offset = 0;
        for (int number = 1; number <= pdf.NumberOfPages; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int pageNumber = number;
            IReadOnlyList<PdfPageBlock> pageBlocks = await Task.Run(() =>
            {
                Page page = ReadPdf(() => pdf.GetPage(pageNumber));
                if (CountTextCharacters(page) == 0)
                {
                    textlessPages.Add(pageNumber);
                }

                return PdfPageLayout.Read(page, outline, cancellationToken);
            }, cancellationToken).ConfigureAwait(false);

            foreach (PdfPageBlock item in pageBlocks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long end = offset + item.Text.Length;
                var location = new SourceLocation(offset, end, pageNumber, pageNumber, regions: item.Regions);
                offset = end + 1;
                yield return new Block(item.Kind, item.Text, location, item.SectionPath, item.HeadingLevel);
            }

            progress?.Report(new IndexingProgress(IndexingStage.Extracting, pageNumber, pdf.NumberOfPages));
        }

        if (offset == 0)
        {
            throw new DocumentProcessingException(DocumentErrorCode.EmptyDocument, "The PDF contains no extractable text.");
        }

        if (textlessPages.Count > 0)
        {
            warnings.Add(new ExtractionWarning(ExtractionWarningCode.PartiallyScanned, textlessPages.ToImmutable(), null));
        }
    }

    private static void CheckTextLayer(PdfDocument pdf, CancellationToken cancellationToken)
    {
        // Count only up to 20 letters per page. Stop once more than 10% of all pages are known
        // to carry sufficient text, so the 90% scan threshold can no longer be reached.
        int textPages = 0;
        bool hasText = false;
        bool hasGraphics = false;
        for (int pageNumber = 1; pageNumber <= pdf.NumberOfPages; pageNumber++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Page page = ReadPdf(() => pdf.GetPage(pageNumber));
            int characters = CountTextCharacters(page);
            if (characters >= MinimumTextCharacters && ++textPages > pdf.NumberOfPages / 10)
            {
                return;
            }

            hasText |= characters > 0;
            hasGraphics |= page.NumberOfImages > 0 || page.Paths.Count > 0;
        }

        // Blank pages with no text or graphics describe an empty document. Image-only scans
        // and documents that reach the sparse-page threshold have an unusable text layer.
        throw !hasText && !hasGraphics
            ? new DocumentProcessingException(DocumentErrorCode.EmptyDocument, "The PDF contains no extractable text.")
            : new DocumentProcessingException(DocumentErrorCode.NoTextLayer, "The PDF has no usable text layer.");
    }

    private static int CountTextCharacters(Page page)
    {
        int count = 0;
        foreach (Letter letter in page.Letters)
        {
            foreach (char character in letter.Value)
            {
                if (character != '\u00AD' && !char.IsWhiteSpace(character) && ++count == MinimumTextCharacters)
                {
                    return count;
                }
            }
        }

        return count;
    }

    private static T ReadPdf<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (PdfDocumentEncryptedException exception)
        {
            throw new DocumentProcessingException(DocumentErrorCode.PasswordProtected, "The PDF is encrypted.", exception);
        }
        catch (Exception exception) when (exception is PdfDocumentFormatException or IOException or
            InvalidOperationException or ArgumentException or NotSupportedException or FormatException or
            IndexOutOfRangeException or KeyNotFoundException or OverflowException)
        {
            throw new DocumentProcessingException(DocumentErrorCode.CorruptedDocument, "The PDF could not be parsed.", exception);
        }
    }
}
