using System.Buffers.Binary;
using System.IO.Compression;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace SmartFileSearch.Desktop;

// Skia's desktop PNG codec has no native reduced-size decode. For large, non-interlaced
// RGB(A) PNGs, reconstruct only two rows at a time and sample into the destination.
internal static class LargePng
{
    internal static Bitmap Decode(Stream source, SKImageInfo info, int width, int height, CancellationToken token)
    {
        source.Position = 24;
        Span<byte> header = stackalloc byte[5];
        source.ReadExactly(header);
        if (header[0] != 8 || header[4] != 0 || info.Width > 100_000 || (long)info.Width * info.Height > 100_000_000)
            throw new NotSupportedException();
        int channels = header[1] switch { 2 => 3, 6 => 4, _ => throw new NotSupportedException() };
        using var chunks = new ImageData(source);
        using var inflater = new ZLibStream(chunks, CompressionMode.Decompress);
        using var output = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var pixels = output.GetPixelSpan();
        byte[] previous = new byte[info.Width * channels], row = new byte[previous.Length];
        int target = 0;
        for (int y = 0; y < info.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int filter = inflater.ReadByte();
            inflater.ReadExactly(row);
            for (int i = 0; i < row.Length; i++)
            {
                int left = i < channels ? 0 : row[i - channels], up = previous[i];
                int predictor = filter switch
                {
                    0 => 0, 1 => left, 2 => up, 3 => (left + up) / 2,
                    4 => Paeth(left, up, i < channels ? 0 : previous[i - channels]),
                    _ => throw new InvalidDataException()
                };
                row[i] = unchecked((byte)(row[i] + predictor));
            }
            if (y == (long)target * info.Height / height)
            {
                for (int x = 0; x < width; x++)
                {
                    int src = (int)((long)x * info.Width / width) * channels;
                    int dst = (target * width + x) * 4;
                    row.AsSpan(src, channels).CopyTo(pixels[dst..]);
                    if (channels == 3) pixels[dst + 3] = 255;
                }
                target++;
            }
            (previous, row) = (row, previous);
        }
        if (inflater.ReadByte() != -1) throw new InvalidDataException();
        return new Bitmap(PixelFormat.Rgba8888, AlphaFormat.Unpremul, output.GetPixels(),
            new PixelSize(width, height), new Vector(96, 96), output.RowBytes);
    }

    private static int Paeth(int left, int up, int diagonal)
    {
        int p = left + up - diagonal;
        int a = Math.Abs(p - left), b = Math.Abs(p - up), c = Math.Abs(p - diagonal);
        return a <= b && a <= c ? left : b <= c ? up : diagonal;
    }

    private sealed class ImageData(Stream input) : Stream
    {
        private int _remaining;
        private bool _end;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_end || buffer.IsEmpty) return 0;
            Span<byte> header = stackalloc byte[8];
            while (_remaining == 0)
            {
                input.Position += 4; // CRC of the preceding chunk
                input.ReadExactly(header);
                int length = BinaryPrimitives.ReadInt32BigEndian(header);
                if (length < 0 || length > input.Length - input.Position - 4) throw new InvalidDataException();
                if (header[4..].SequenceEqual("IDAT"u8)) _remaining = length;
                else if (header[4..].SequenceEqual("IEND"u8)) { _end = true; return 0; }
                else input.Position += length;
            }
            int read = input.Read(buffer[..Math.Min(buffer.Length, _remaining)]);
            _remaining -= read;
            return read;
        }

        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
