using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Search.Analysis;
using SmartFileSearch.DocumentProcessing.FormatDetection;
using SmartFileSearch.Infrastructure.Storage;
using SmartFileSearch.Search.Engine;
using SmartFileSearch.Search.Indexing;
using SmartFileSearch.Search.Thesaurus;

namespace SmartFileSearch.Application.Library;

/// <summary>Owns the services and disposable readers for one local search library.</summary>
public sealed class LocalSearchLibrary : IDisposable
{
    private readonly SqliteDocumentRegistry _registry;
    private readonly LuceneDocumentIndex _index;
    private readonly FileThesaurusProvider _thesaurus;

    public LocalSearchLibrary(string? dataDirectory = null)
    {
        var paths = new StoragePaths(dataDirectory);
        var versions = new IndexVersionProvider();
        _registry = new SqliteDocumentRegistry(paths);
        _index = new LuceneDocumentIndex(paths.IndexesDirectory);
        var dictionaries = new DirectoryInfo(paths.UserDictionariesDirectory);
        _thesaurus = new FileThesaurusProvider(
            Path.Combine(AppContext.BaseDirectory, "dictionaries", "thesaurus", "demo-payments.json"),
            dictionaries.Exists
                ? dictionaries.EnumerateFiles("*.json").OrderBy(file => file.Name, StringComparer.Ordinal)
                    .Select(file => (file.FullName, true))
                : []);
        Documents = new DocumentLibrary(_registry, new DocumentFormatDetector(), versions, _index);
        Indexer = new DocumentIndexingService(Documents, _registry, versions, _index);
        Search = new SearchEngine(_index, _thesaurus);
    }

    public DocumentLibrary Documents { get; }
    public DocumentIndexingService Indexer { get; }
    public ISearchEngine Search { get; }

    private static readonly Lazy<Task> DictionaryPreload = new(() => Task.Run(AnalysisDictionaries.Preload));

    public static Task PreloadDictionariesAsync() => DictionaryPreload.Value;

    public static bool IsDatabaseInUse(Exception exception) => exception is DocumentDatabaseInUseException;

    internal Task<Fragment?> GetFragmentAsync(Guid documentId, int fragmentId, CancellationToken cancellationToken) =>
        _index.GetFragmentAsync(documentId, fragmentId, cancellationToken);

    public void Dispose()
    {
        _thesaurus.Dispose();
        _index.Dispose();
        _registry.Dispose();
    }
}
