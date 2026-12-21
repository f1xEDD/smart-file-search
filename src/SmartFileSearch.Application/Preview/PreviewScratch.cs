namespace SmartFileSearch.Application.Preview;

internal static class PreviewScratch
{
    private static string SnapshotDirectory(string dataDirectory)
    {
        string path = Path.Combine(dataDirectory, "temp");
        if (new DirectoryInfo(path).LinkTarget is not null) throw new IOException();
        return path;
    }

    internal static void Cleanup(string dataDirectory)
    {
        try
        {
            string directory = SnapshotDirectory(dataDirectory);
            if (!Directory.Exists(directory)) return;
            foreach (string path in Directory.EnumerateFiles(directory, "pdf-*.tmp"))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                if (name.Length != 36 || !Guid.TryParseExact(name.AsSpan(4), "N", out _)) continue;
                try { File.Delete(path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static FileStream Create(string? dataDirectory = null)
    {
        string path = dataDirectory is null ? Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()) :
            Path.Combine(Directory.CreateDirectory(SnapshotDirectory(dataDirectory)).FullName, $"pdf-{Guid.NewGuid():N}.tmp");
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
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }
}
