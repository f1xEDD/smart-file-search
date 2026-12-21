using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace SmartFileSearch.Answers;

internal static class ModelIdentity
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, (long Size, DateTime Written, string Id)> Cache = new(StringComparer.Ordinal);
    public static string Read(FileStream stream)
    {
        // Small files are cheaper to read and can be rewritten with a preserved timestamp.
        if (stream.Length <= 64 * 1024) return Hash(stream);
        var written = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
        lock (Gate)
        {
            if (Cache.TryGetValue(stream.Name, out var item) && item.Size == stream.Length && item.Written == written)
                return item.Id;
            string id = Hash(stream);
            if (Cache.Count >= 16) Cache.Clear();
            Cache[stream.Name] = (stream.Length, written, id);
            return id;
        }
    }

    private static string Hash(FileStream stream)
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
