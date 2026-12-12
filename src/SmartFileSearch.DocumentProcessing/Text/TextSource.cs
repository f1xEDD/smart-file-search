using System.Text;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;

namespace SmartFileSearch.DocumentProcessing.Text;

internal static class TextSource
{
    private const int BufferSize = 16 * 1024;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    public static async Task<StreamReader> OpenAsync(string path, IProgress<IndexingProgress>? progress,
        CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            byte[] header = new byte[4];
            int count = await stream.ReadAtLeastAsync(header, header.Length, false, cancellationToken)
                .ConfigureAwait(false);
            (Encoding encoding, int preamble) = DetectBom(header.AsSpan(0, count));
            if (preamble == 0)
            {
                stream.Position = 0;
                if (!await IsUtf8Async(stream, cancellationToken).ConfigureAwait(false))
                {
                    encoding = CodePagesEncodingProvider.Instance.GetEncoding(1251)!;
                }
            }

            stream.Position = preamble;
            progress?.Report(new IndexingProgress(IndexingStage.Extracting, 0, stream.Length,
                $"Encoding: {encoding.WebName}"));
            return new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: false, BufferSize);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static (Encoding, int) DetectBom(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith<byte>([0xFF, 0xFE, 0, 0])) return (new UTF32Encoding(false, false, true), 4);
        if (header.StartsWith<byte>([0, 0, 0xFE, 0xFF])) return (new UTF32Encoding(true, false, true), 4);
        if (header.StartsWith<byte>([0xFF, 0xFE])) return (new UnicodeEncoding(false, false, true), 2);
        if (header.StartsWith<byte>([0xFE, 0xFF])) return (new UnicodeEncoding(true, false, true), 2);
        if (header.StartsWith<byte>([0xEF, 0xBB, 0xBF])) return (StrictUtf8, 3);
        return (StrictUtf8, 0);
    }

    private static async Task<bool> IsUtf8Async(Stream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, StrictUtf8, detectEncodingFromByteOrderMarks: false,
            BufferSize, leaveOpen: true);
        char[] buffer = new char[BufferSize];
        try
        {
            while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    public static DocumentProcessingException InvalidEncoding(string path, DecoderFallbackException exception) =>
        new(DocumentErrorCode.CorruptedDocument, $"Invalid byte sequence in '{path}'.", exception);

    public static DocumentProcessingException Empty(string path) =>
        new(DocumentErrorCode.EmptyDocument, $"The document has no text: '{path}'.");
}
