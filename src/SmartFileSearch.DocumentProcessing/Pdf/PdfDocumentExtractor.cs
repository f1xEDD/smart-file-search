using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.DocumentProcessing.FormatDetection;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Exceptions;

[assembly: InternalsVisibleTo("SmartFileSearch.UnitTests")]

namespace SmartFileSearch.DocumentProcessing.Pdf;

/// <summary>Streams the textual structure and page coordinates of a PDF.</summary>
public sealed class PdfDocumentExtractor : IDocumentExtractor
{
    private const long LargeDocumentBytes = 500L * 1024 * 1024;
    private const int MinimumTextCharacters = 20;
    private readonly long _largeDocumentBytes;
    private readonly Func<Page, IReadOnlyList<Letter>, CancellationToken, List<PdfPageLine>> _readLayout;

    public PdfDocumentExtractor() : this(LargeDocumentBytes)
    {
    }

    internal PdfDocumentExtractor(long largeDocumentBytes = LargeDocumentBytes,
        Func<Page, IReadOnlyList<Letter>, CancellationToken, List<PdfPageLine>>? readLayout = null)
    {
        _largeDocumentBytes = largeDocumentBytes;
        _readLayout = readLayout ?? PdfPageLayout.ReadLines;
    }

    public DocumentFormat Format => DocumentFormat.Pdf;

    public bool CanHandle(string path, ReadOnlySpan<byte> header) => DocumentFormatDetector.HasPdfSignature(path, header);

    public Task<ExtractedDocument> ExtractAsync(
        string path, IProgress<IndexingProgress>? progress, CancellationToken cancellationToken) =>
        Task.Run(() => Open(path, progress, cancellationToken), cancellationToken);

    private ExtractedDocument Open(
        string path, IProgress<IndexingProgress>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        PdfDocument? pdf = null;
        try
        {
            // The path overload reads the entire file. The seekable stream overload leaves it open.
            pdf = ReadPdf(() => OpenPdf(stream));
            var metadata = ReadPdf(() => new DocumentMetadata(pdf.Information.Title, pdf.Information.Author,
                pdf.Information.GetCreatedDateTimeOffset(), pdf.Information.GetModifiedDateTimeOffset(), pdf.NumberOfPages));
            var warnings = ImmutableArray.CreateBuilder<ExtractionWarning>();
            if (stream.Length > _largeDocumentBytes)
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

    private async IAsyncEnumerable<Block> ReadBlocksAsync(PdfDocument pdf,
        ImmutableArray<ExtractionWarning>.Builder warnings, IProgress<IndexingProgress>? progress,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        PdfOutline outline = await Task.Run(() => ReadPdf(() => new PdfOutline(pdf)), cancellationToken).ConfigureAwait(false);
        var headings = new PdfHeadings();
        var margins = new PdfRunningMargins();
        var scannedPages = ImmutableArray.CreateBuilder<int>();
        PdfPageBlock? pending = null;
        long offset = 0;
        for (int number = 1; number <= pdf.NumberOfPages; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int pageNumber = number;
            List<Block> blocks = await Task.Run(() => ReadPdf(() =>
            {
                PdfPageContent page = ReadPage(pdf, pageNumber, cancellationToken);
                if (page.IsScanned)
                {
                    scannedPages.Add(pageNumber);
                }

                margins.Add(page);
                bool lastPage = pageNumber == pdf.NumberOfPages;
                List<Block> ready = [];
                foreach (PdfPageContent buffered in margins.TakeReady(lastPage))
                {
                    List<PdfPageBlock> pageBlocks = PdfPageLayout.ReadBlocks(buffered.Number, buffered.Lines,
                        outline, headings, cancellationToken);
                    if (pending is not null)
                    {
                        if (pageBlocks.Count > 0 && JoinParagraphs(pending, pageBlocks[0]) is { } joined)
                        {
                            PdfPageBlock first = pageBlocks[0];
                            int split = first.Text.LastIndexOf(' ');
                            if (pageBlocks.Count == 1 && buffered.Number < pdf.NumberOfPages &&
                                IsHyphenatedParagraph(first) && split >= 0)
                            {
                                // Release the finished text when the same paragraph breaks across another page.
                                // Carry only the unfinished word and its region to keep the buffer bounded.
                                int offsetInJoined = joined.Text.Length - first.Text.Length + split;
                                ready.Add(Locate(joined with { Text = joined.Text[..offsetInJoined] }));
                                pageBlocks[0] = first with { Text = first.Text[(split + 1)..], Regions = [first.Regions[^1]] };
                            }
                            else
                            {
                                pageBlocks[0] = joined;
                            }
                        }
                        else
                        {
                            ready.Add(Locate(pending));
                        }

                        pending = null;
                    }

                    if (pageBlocks.Count > 0 && IsHyphenatedParagraph(pageBlocks[^1]))
                    {
                        pending = pageBlocks[^1];
                        pageBlocks.RemoveAt(pageBlocks.Count - 1);
                    }

                    ready.AddRange(pageBlocks.Select(Locate));
                }

                if (lastPage && pending is not null)
                {
                    ready.Add(Locate(pending));
                    pending = null;
                }

                return ready;
            }), cancellationToken).ConfigureAwait(false);

            progress?.Report(new IndexingProgress(IndexingStage.Extracting, pageNumber, pdf.NumberOfPages));
            foreach (Block block in blocks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return block;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (scannedPages.Count > 0 && 10L * scannedPages.Count >= 9L * pdf.NumberOfPages)
        {
            throw new DocumentProcessingException(DocumentErrorCode.NoTextLayer, "The PDF has no usable text layer.");
        }

        if (offset == 0)
        {
            throw new DocumentProcessingException(DocumentErrorCode.EmptyDocument, "The PDF contains no extractable text.");
        }

        if (scannedPages.Count > 0)
        {
            warnings.Add(new ExtractionWarning(ExtractionWarningCode.PartiallyScanned, scannedPages.ToImmutable(), null));
        }

        Block Locate(PdfPageBlock item)
        {
            long end = offset + item.Text.Length;
            var location = new SourceLocation(offset, end, item.Regions[0].PageNumber,
                item.Regions[^1].PageNumber, regions: item.Regions);
            offset = end + 1;
            return new Block(item.Kind, item.Text, location, item.SectionPath, item.HeadingLevel);
        }
    }

    private PdfPageContent ReadPage(PdfDocument pdf, int pageNumber, CancellationToken cancellationToken)
    {
        Page page = pdf.GetPage(pageNumber);
        cancellationToken.ThrowIfCancellationRequested();
        Letter[] letters = page.Letters.Where(PdfPageLayout.HasFiniteCoordinates).ToArray();
        bool scanned = page.NumberOfImages > 0 && CountTextCharacters(letters) < MinimumTextCharacters;
        return new PdfPageContent(pageNumber, page.Height, _readLayout(page, letters, cancellationToken), scanned);
    }

    private static bool IsHyphenatedParagraph(PdfPageBlock block) =>
        block.Kind == BlockKind.Paragraph && (block.EndsWithSoftHyphen || PdfPageLayout.EndsWithHyphen(block.Text));

    private static PdfPageBlock? JoinParagraphs(PdfPageBlock left, PdfPageBlock right)
    {
        if (right.Kind == BlockKind.Paragraph && left.Regions[^1].PageNumber + 1 == right.Regions[0].PageNumber &&
            left.SectionPath.Headings.SequenceEqual(right.SectionPath.Headings) &&
            PdfPageLayout.TryJoinHyphen(left.Text, left.EndsWithSoftHyphen, right.Text, out bool removeHyphen))
        {
            return right with
            {
                Text = string.Concat(left.Text.AsSpan(0, left.Text.Length - (removeHyphen ? 1 : 0)), right.Text),
                Regions = left.Regions.AddRange(right.Regions)
            };
        }

        return null;
    }

    private static int CountTextCharacters(IReadOnlyList<Letter> letters)
    {
        int count = 0;
        foreach (Letter letter in letters)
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

    private static PdfDocument OpenPdf(Stream stream)
    {
        try
        {
            return PdfDocument.Open(stream, new ParsingOptions { MaxStackDepth = 128 });
        }
        catch (PdfDocumentEncryptedException exception)
        {
            throw new DocumentProcessingException(DocumentErrorCode.PasswordProtected,
                "The PDF requires a password to open.", exception);
        }
    }

    private static T ReadPdf<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or DocumentProcessingException))
        {
            throw new DocumentProcessingException(DocumentErrorCode.CorruptedDocument, "The PDF could not be parsed.", exception);
        }
    }
}
