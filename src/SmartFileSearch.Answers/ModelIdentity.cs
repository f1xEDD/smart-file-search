using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace SmartFileSearch.Answers;

internal static class ModelIdentity
{
    // Bounded work on every inspection, including replacements preserving the path and timestamp.
    public static string Read(FileStream stream)
    {
        int length = (int)Math.Min(stream.Length, 64 * 1024);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length + sizeof(long));
        try
        {
            BinaryPrimitives.WriteInt64LittleEndian(buffer, stream.Length);
            stream.Position = 0;
            stream.ReadExactly(buffer.AsSpan(sizeof(long), length));
            return Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, length + sizeof(long))));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
