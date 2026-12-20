namespace SmartFileSearch.Infrastructure.Storage;

/// <summary>Resolves all paths belonging to the local application data directory.</summary>
public sealed class StoragePaths
{
    public StoragePaths(string? dataDirectory = null)
    {
        if (dataDirectory?.Contains('\0') == true)
        {
            throw new ArgumentException("The storage directory path contains a null character.", nameof(dataDirectory));
        }

        DataDirectory = LocalPath.Resolve(dataDirectory ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify), "SmartFileSearch"));

        foreach (string name in new[] { "indexes", "dictionaries", "dictionaries/user", "settings.json",
                     "app.db", "app.db-wal", "app.db-shm", "app.db-journal", "app.db.use.lock", "app.db.init.lock" })
        {
            string path = Path.GetFullPath(name, DataDirectory);
            if (!string.Equals(path, LocalPath.Resolve(path),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new IOException($"The data directory entry is a symbolic link: '{path}'.");
            }
        }
    }

    public string DataDirectory { get; }

    public string DatabasePath => Path.Combine(DataDirectory, "app.db");

    public string IndexesDirectory => Path.Combine(DataDirectory, "indexes");

    public string UserDictionariesDirectory => Path.Combine(DataDirectory, "dictionaries", "user");

    public string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    public string GetIndexDirectory(Guid documentId) => Path.Combine(IndexesDirectory, documentId.ToString("D"));
}
