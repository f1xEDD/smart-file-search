namespace SmartFileSearch.Infrastructure.Storage;

/// <summary>Resolves all paths belonging to the local application data directory.</summary>
public sealed class StoragePaths(string? dataDirectory = null)
{
    public string DataDirectory { get; } = Path.GetFullPath(dataDirectory ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "SmartFileSearch"));

    public string DatabasePath => Path.Combine(DataDirectory, "app.db");

    public string IndexesDirectory => Path.Combine(DataDirectory, "indexes");

    public string UserDictionariesDirectory => Path.Combine(DataDirectory, "dictionaries", "user");

    public string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    public string GetIndexDirectory(Guid documentId) => Path.Combine(IndexesDirectory, documentId.ToString("D"));
}
