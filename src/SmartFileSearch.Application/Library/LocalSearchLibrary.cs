using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.History;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Infrastructure.Storage;
using SmartFileSearch.Search.Indexing;

namespace SmartFileSearch.Application.Library;

/// <summary>Owns the services and disposable readers for one local search library.</summary>
public sealed class LocalSearchLibrary : IDisposable
{
    private readonly ServiceProvider _services;

    public LocalSearchLibrary(string? dataDirectory = null) =>
        _services = new ServiceCollection().AddSmartFileSearch(new SmartFileSearchOptions(dataDirectory))
            .BuildServiceProvider();

    public DocumentLibrary Documents => _services.GetRequiredService<DocumentLibrary>();
    public DocumentIndexingService Indexer => _services.GetRequiredService<DocumentIndexingService>();
    public ISearchEngine Search => _services.GetRequiredService<ISearchEngine>();
    internal IIndexingService Indexing => _services.GetRequiredService<IIndexingService>();
    internal IDocumentService DocumentService => _services.GetRequiredService<IDocumentService>();
    internal IQueryHistory History => _services.GetRequiredService<IQueryHistory>();

    public static Task PreloadDictionariesAsync() => AppInitializer.PreloadDictionariesAsync();

    public static bool IsDatabaseInUse(Exception exception) => exception is DocumentDatabaseInUseException;

    internal Task<Fragment?> GetFragmentAsync(Guid documentId, int fragmentId, CancellationToken cancellationToken) =>
        _services.GetRequiredService<IDocumentIndexReader>().GetFragmentAsync(documentId, fragmentId, cancellationToken);

    public void Dispose() => _services.Dispose();
}
