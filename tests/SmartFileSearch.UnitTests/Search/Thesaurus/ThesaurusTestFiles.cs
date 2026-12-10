namespace SmartFileSearch.UnitTests.Search.Thesaurus;

internal sealed class ThesaurusTestFiles : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sfs-thesaurus-");

    public static string DemoPath { get; } =
        Path.Combine(AppContext.BaseDirectory, "dictionaries", "thesaurus", "demo-payments.json");

    public string PathFor(string name) => Path.Combine(_directory.FullName, name);

    public async Task<string> WriteAsync(string name, string json, CancellationToken cancellationToken)
    {
        string path = PathFor(name);
        await File.WriteAllTextAsync(path, json, cancellationToken);
        return path;
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
