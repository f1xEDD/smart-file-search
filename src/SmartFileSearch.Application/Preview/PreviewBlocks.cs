using System.Collections;
using System.Text.Json;

namespace SmartFileSearch.Application.Preview;

// Keep a small prefix in memory. Larger streams spill to a private, delete-on-close file.
// Only offsets, not paragraph content, are needed to scroll through an unrealized range.
internal sealed class PreviewBlocks(CancellationToken lifetime) : IReadOnlyList<PreviewBlock>
{
    private readonly List<Entry> _entries = [];
    private readonly Lock _gate = new();
    private Entry Read(int index) { lock (_gate) return _entries[index]; }
    private void Append(Entry entry) { lock (_gate) _entries.Add(entry); }
    private FileStream? _file;
    private long _position;
    private long _budget = 2 * 1024 * 1024;

    public int Count { get { lock (_gate) return _entries.Count; } }
    public long Offset(int index) => Read(index).Offset;

    public void Add(PreviewBlock block)
    {
        _budget -= block.Text.Length * 2L + (block.Style?.Runs.Length ?? 0) * 64L + 128;
        if (_budget > 0 || block.Text.Length == 0 && block.Style is null)
        {
            Append(new(block.Offset, block, 0, 0));
            return;
        }

        if (_file is null)
        {
            string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
                Options = FileOptions.RandomAccess | (OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None)
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var stream = new FileStream(path, options);
            try
            {
                if (!OperatingSystem.IsWindows()) File.Delete(path);
            }
            catch { stream.Dispose(); throw; }
            _file = stream;
            lifetime.Register(static handle => ((FileStream)handle!).Dispose(), stream);
        }
        lifetime.ThrowIfCancellationRequested();
        byte[] buffer = JsonSerializer.SerializeToUtf8Bytes(block);
        RandomAccess.Write(_file.SafeFileHandle, buffer, _position);
        Append(new(block.Offset, null, _position, buffer.Length));
        _position += buffer.Length;
    }

    public PreviewBlock this[int index]
    {
        get
        {
            var entry = Read(index);
            if (entry.Block is not null) return entry.Block;
            lifetime.ThrowIfCancellationRequested();
            byte[] buffer = new byte[entry.Length];
            int read = 0;
            while (read < buffer.Length)
            {
                int count = RandomAccess.Read(_file!.SafeFileHandle, buffer.AsSpan(read), entry.Position + read);
                if (count == 0) throw new EndOfStreamException();
                read += count;
            }
            return JsonSerializer.Deserialize<PreviewBlock>(buffer) ?? throw new InvalidDataException();
        }
    }

    public IEnumerator<PreviewBlock> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private readonly record struct Entry(long Offset, PreviewBlock? Block, long Position, int Length);
}
