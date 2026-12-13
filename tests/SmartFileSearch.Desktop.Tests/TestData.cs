namespace SmartFileSearch.Desktop.Tests;

internal sealed class TestData : IDisposable
{
    public static string RepositoryRoot { get; } = FindRepositoryRoot();

    public string Path { get; } = Directory.CreateTempSubdirectory("SmartFileSearch.Desktop.Tests-").FullName;

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(directory.FullName, "SmartFileSearch.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not find the repository from the test output.");
    }

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
