using System.Buffers.Binary;
using System.Numerics.Tensors;
using System.Security.Cryptography;
using System.Text;

namespace SmartFileSearch.Application.Searching;

internal sealed class VectorIndexFile(int dimension, int count)
{
    private const int Version = 1;
    private const int ChecksumOffset = 64;
    private const int HeaderSize = ChecksumOffset + 32;
    private const int MaxDimension = 8192;
    private const int BufferSize = 64 * 1024;
    private readonly Half[] _vectors = new Half[checked(dimension * count)];

    public int Dimension => dimension;
    public int Count => count;
    public long StoredBytes => HeaderSize + MemoryBytes;
    public long MemoryBytes => (long)_vectors.Length * sizeof(ushort);

    public void Copy(int source, int destination) =>
        Array.Copy(_vectors, source * dimension, _vectors, destination * dimension, dimension);

    public void Set(int ordinal, float[] vector)
    {
        if (vector.Length != dimension || vector.Any(value => !float.IsFinite(value) || Math.Abs(value) > 1.001))
        {
            throw new InvalidDataException("Invalid embedding vector.");
        }

        for (int i = 0; i < dimension; i++)
        {
            _vectors[ordinal * dimension + i] = (Half)vector[i];
        }
    }

    public float Similarity(int ordinal, float[] query)
    {
        Span<float> row = stackalloc float[dimension];
        TensorPrimitives.ConvertToSingle(_vectors.AsSpan(ordinal * dimension, dimension), row);
        return Math.Clamp(TensorPrimitives.Dot(query, row), -1f, 1f);
    }

    public (int Ordinal, float Similarity)[] Top(float[] query, int limit, float minimum, CancellationToken cancellationToken)
    {
        if (query.Length != dimension)
        {
            return [];
        }

        var top = new PriorityQueue<int, (float Similarity, int NegativeOrdinal)>(limit);
        var vector = new float[dimension];
        for (int ordinal = 0; ordinal < count; ordinal++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int offset = ordinal * dimension;
            TensorPrimitives.ConvertToSingle(_vectors.AsSpan(offset, dimension), vector);
            // Both inputs are L2-normalized by the generator before half-precision storage.
            float similarity = Math.Clamp(TensorPrimitives.Dot(query, vector), -1f, 1f);
            if (similarity >= minimum)
            {
                var priority = (similarity, -ordinal);
                if (top.Count < limit)
                {
                    top.Enqueue(ordinal, priority);
                }
                else
                {
                    top.EnqueueDequeue(ordinal, priority);
                }
            }
        }

        var ordered = new (int, float)[top.Count];
        for (int i = ordered.Length - 1; i >= 0; i--)
        {
            top.TryDequeue(out int ordinal, out var priority);
            ordered[i] = (ordinal, priority.Similarity);
        }

        return ordered;
    }

    // A checkpoint is a sequence of independently checksummed batches. A torn final
    // write loses only that batch. The published v1 file is never opened for writing.
    internal async Task AppendBatchAsync(FileStream stream, Guid generation, string modelId, int offset,
        int length, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[HeaderSize + length * dimension * 2];
        GetHeader(generation, modelId, dimension, count).CopyTo(buffer, 0);
        for (int i = 0; i < length * dimension; i++)
            BinaryPrimitives.WriteHalfLittleEndian(buffer.AsSpan(HeaderSize + 2 * i), _vectors[offset * dimension + i]);
        BinaryPrimitives.WriteInt32LittleEndian(buffer, length);
        SealBatch(buffer, offset);
        await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void SealBatch(byte[] buffer, int offset)
    {
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(ChecksumOffset), offset);
        byte[] digest = SHA256.HashData(buffer);
        digest.CopyTo(buffer, ChecksumOffset);
    }

    internal static async Task<(VectorIndexFile? File, int Completed)> ResumeAsync(FileStream stream, Guid generation,
        string modelId, int count, CancellationToken cancellationToken)
    {
        VectorIndexFile? file = null;
        int offset = 0;
        long validEnd = 0;
        byte[] header = new byte[HeaderSize];
        stream.Position = 0;
        while (offset < count && stream.Length - stream.Position >= HeaderSize)
        {
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            int size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(56));
            int length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is < 1 or > 16 || length > count - offset || size is < 1 or > MaxDimension || (long)size * count > Array.MaxLength ||
                file is not null && size != file.Dimension || stream.Length - stream.Position < length * size * 2)
                break;
            byte[] buffer = new byte[HeaderSize + length * size * 2];
            GetHeader(generation, modelId, size, count).CopyTo(buffer, 0);
            BinaryPrimitives.WriteInt32LittleEndian(buffer, length);
            await stream.ReadExactlyAsync(buffer.AsMemory(HeaderSize), cancellationToken).ConfigureAwait(false);
            SealBatch(buffer, offset);
            if (!buffer.AsSpan(0, HeaderSize).SequenceEqual(header)) break;
            file ??= new VectorIndexFile(size, count);
            for (int i = 0; i < length * size; i++)
                file._vectors[offset * size + i] = BinaryPrimitives.ReadHalfLittleEndian(buffer.AsSpan(HeaderSize + 2 * i));
            offset += length;
            validEnd = stream.Position;
        }

        stream.SetLength(validEnd);
        stream.Position = validEnd;
        return (file, offset);
    }

    public async Task WriteAsync(string path, Guid generation, string modelId, CancellationToken cancellationToken)
    {
        byte[] header = GetHeader(generation, modelId, dimension, count);
        using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        checksum.AppendData(header.AsSpan(0, ChecksumOffset));
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        var buffer = new byte[BufferSize];
        for (int offset = 0; offset < _vectors.Length;)
        {
            int length = Math.Min(buffer.Length / 2, _vectors.Length - offset);
            for (int i = 0; i < length; i++)
            {
                BinaryPrimitives.WriteHalfLittleEndian(buffer.AsSpan(i * 2), _vectors[offset + i]);
            }

            checksum.AppendData(buffer.AsSpan(0, length * 2));
            await stream.WriteAsync(buffer.AsMemory(0, length * 2), cancellationToken).ConfigureAwait(false);
            offset += length;
        }

        stream.Position = ChecksumOffset;
        await stream.WriteAsync(checksum.GetHashAndReset(), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<VectorIndexFile?> ReadAsync(string path, Guid generation, string modelId, int expectedCount,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var header = new byte[HeaderSize];
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            int dimension = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(56));
            int count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(60));
            long elements = (long)dimension * count;
            if (dimension is < 1 or > MaxDimension || count != expectedCount || count < 1 || elements > Array.MaxLength ||
                stream.Length != HeaderSize + elements * 2 ||
                !header.AsSpan(0, ChecksumOffset).SequenceEqual(GetHeader(generation, modelId, dimension, count).AsSpan(0, ChecksumOffset)))
            {
                return null;
            }

            using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            checksum.AppendData(header.AsSpan(0, ChecksumOffset));
            var index = new VectorIndexFile(dimension, count);
            var buffer = new byte[BufferSize];
            for (int offset = 0; offset < index._vectors.Length;)
            {
                int length = Math.Min(buffer.Length / 2, index._vectors.Length - offset);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, length * 2), cancellationToken).ConfigureAwait(false);
                checksum.AppendData(buffer.AsSpan(0, length * 2));
                for (int i = 0; i < length; i++)
                {
                    index._vectors[offset + i] = BinaryPrimitives.ReadHalfLittleEndian(buffer.AsSpan(i * 2));
                }

                offset += length;
            }

            return header.AsSpan(ChecksumOffset).SequenceEqual(checksum.GetHashAndReset()) ? index : null;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or EndOfStreamException)
        {
            return null;
        }
    }

    private static byte[] GetHeader(Guid generation, string modelId, int dimension, int count)
    {
        var header = new byte[HeaderSize];
        "SFSV"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), Version);
        generation.TryWriteBytes(header.AsSpan(8, 16));
        SHA256.HashData(Encoding.UTF8.GetBytes(modelId), header.AsSpan(24, 32));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(56), dimension);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(60), count);
        return header;
    }
}
