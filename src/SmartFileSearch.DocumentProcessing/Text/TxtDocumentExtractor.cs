using System.Runtime.CompilerServices;
using System.Text;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.DocumentProcessing.FormatDetection;

namespace SmartFileSearch.DocumentProcessing.Text;

public sealed class TxtDocumentExtractor : IDocumentExtractor
{
    private const int BlockLimit = 4000;

    public DocumentFormat Format => DocumentFormat.Txt;

    public bool CanHandle(string path, ReadOnlySpan<byte> header) =>
        DocumentFormatDetector.IsTextCandidate(path, header, Format);

    public async Task<ExtractedDocument> ExtractAsync(string path, IProgress<IndexingProgress>? progress,
        CancellationToken cancellationToken)
    {
        var reader = await TextSource.OpenAsync(path, progress, cancellationToken).ConfigureAwait(false);
        return new ExtractedDocument(new DocumentMetadata(), token => ReadBlocksAsync(reader, path, progress, token),
            disposeAsync: () =>
            {
                reader.Dispose();
                return ValueTask.CompletedTask;
            });
    }

    private static async IAsyncEnumerable<Block> ReadBlocksAsync(StreamReader reader, string path,
        IProgress<IndexingProgress>? progress, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var blocks = new CanonicalBlocks();
        var paragraph = new StringBuilder(BlockLimit);
        char[] line = new char[BlockLimit + 1];
        char[] input = new char[16 * 1024];
        int length = 0;
        int lineNumber = 1;
        int paragraphStart = 1;
        int paragraphEnd = 1;
        bool longLine = false;
        bool pastCr = false;
        bool emitted = false;
        long totalBytes = reader.BaseStream.Length;
        long progressInterval = Math.Max(1, (totalBytes - 1) / 100 + 1);
        long lastReported = 0;
        int count;
        do
        {
            try
            {
                count = await reader.ReadAsync(input.AsMemory(), cancellationToken).ConfigureAwait(false);
            }
            catch (DecoderFallbackException exception)
            {
                throw TextSource.InvalidEncoding(path, exception);
            }

            cancellationToken.ThrowIfCancellationRequested();
            // At EOF, finish the last line and flush the current paragraph.
            for (int i = 0; i < Math.Max(count, 1); i++)
            {
                char raw = count == 0 ? '\n' : input[i];
                bool skipLf = pastCr && raw == '\n' && count != 0;
                pastCr = raw == '\r';
                if (skipLf || CanonicalBlocks.NormalizeChar(raw) is not { } value)
                {
                    continue;
                }

                if (value == '\n')
                {
                    bool blank = line.AsSpan(0, length).IsWhiteSpace();
                    if (longLine && !blank)
                    {
                        yield return Emit(new string(line, 0, length), lineNumber, lineNumber);
                    }
                    else if (!blank)
                    {
                        if (paragraph.Length == 0) paragraphStart = lineNumber;
                        else paragraph.Append('\n');
                        paragraph.Append(line, 0, length);
                        paragraphEnd = lineNumber;
                    }

                    if (paragraph.Length > 0 && (blank || paragraph.Length >= BlockLimit || count == 0))
                    {
                        yield return FlushParagraph();
                    }

                    lineNumber++;
                    length = 0;
                    longLine = false;
                    continue;
                }

                line[length++] = value;
                if (length <= BlockLimit)
                {
                    continue;
                }

                if (paragraph.Length > 0)
                {
                    yield return FlushParagraph();
                }

                longLine = true;
                int space = line.AsSpan(0, BlockLimit).LastIndexOf(' ');
                int end = space > 0 ? space : char.IsSurrogatePair(line[BlockLimit - 1], line[BlockLimit])
                    ? BlockLimit - 1 : BlockLimit;
                if (!line.AsSpan(0, end).IsWhiteSpace())
                {
                    yield return Emit(new string(line, 0, end), lineNumber, lineNumber);
                }

                int next = space > 0 ? end + 1 : end;
                length -= next;
                Array.Copy(line, next, line, 0, length);
            }

            long processed = reader.BaseStream.Position;
            if (processed - lastReported >= progressInterval || (processed == totalBytes && processed > lastReported))
            {
                progress?.Report(new IndexingProgress(IndexingStage.Extracting, processed, totalBytes));
                lastReported = processed;
            }
        } while (count != 0);

        if (!emitted)
        {
            throw TextSource.Empty(path);
        }

        Block FlushParagraph()
        {
            Block block = Emit(paragraph.ToString(), paragraphStart, paragraphEnd);
            paragraph.Clear();
            return block;
        }

        Block Emit(string text, int start, int end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            emitted = true;
            return blocks.Add(BlockKind.Paragraph, text, start, end);
        }
    }
}
