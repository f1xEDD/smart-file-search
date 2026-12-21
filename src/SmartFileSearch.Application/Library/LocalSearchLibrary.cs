using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Answers;
using SmartFileSearch.Application.Answers;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.History;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Infrastructure.Storage;
using SmartFileSearch.Search.Indexing;

namespace SmartFileSearch.Application.Library;

/// <summary>Owns the services and disposable readers for one local search library.</summary>
public sealed class LocalSearchLibrary : IDisposable
{
    private readonly ServiceProvider _services;

    public LocalSearchLibrary(string? dataDirectory = null) : this(dataDirectory, null) { }

    internal LocalSearchLibrary(string? dataDirectory, IIndexVolumeSpace? indexVolumeSpace,
        string? answerModelPath = null, bool answerCpuOnly = false, string? embeddingModelPath = null,
        bool embeddingCpuOnly = false, bool enableSemanticSearch = true, string? rerankModelPath = null, bool repairVectors = true)
    {
        var services = new ServiceCollection().AddSmartFileSearch(new SmartFileSearchOptions(dataDirectory)
        {
            AnswerModelPath = answerModelPath,
            AnswerCpuOnly = answerCpuOnly,
            EmbeddingModelPath = embeddingModelPath,
            RerankModelPath = rerankModelPath,
            RepairVectors = repairVectors,
            EmbeddingCpuOnly = embeddingCpuOnly,
            EnableSemanticSearch = enableSemanticSearch
        });
        if (indexVolumeSpace is not null)
        {
            services.AddSingleton(indexVolumeSpace);
        }
        _services = services.BuildServiceProvider();
    }

    public DocumentLibrary Documents => _services.GetRequiredService<DocumentLibrary>();
    public DocumentIndexingService Indexer => _services.GetRequiredService<DocumentIndexingService>();
    public ISearchEngine Search => _services.GetRequiredService<ISearchEngine>();
    internal Task<SearchResponse?> SemanticOnlyAsync(Guid documentId, SearchQuery query, CancellationToken cancellationToken) =>
        Search is HybridSearchEngine hybrid ? hybrid.SemanticOnlyAsync(documentId, query, cancellationToken)
            : Task.FromResult<SearchResponse?>(null);

    internal ISettingsStore Settings => _services.GetRequiredService<ISettingsStore>();
    public IAnswerService Answers => _services.GetRequiredService<IAnswerService>();
    internal IAnswerGenerator AnswerGenerator => _services.GetRequiredService<IAnswerGenerator>();
    internal IEmbeddingGenerator EmbeddingGenerator => _services.GetRequiredService<IEmbeddingGenerator>();
    internal IIndexingService Indexing => _services.GetRequiredService<IIndexingService>();
    internal IDocumentService DocumentService => _services.GetRequiredService<IDocumentService>();
    internal IQueryHistory History => _services.GetRequiredService<IQueryHistory>();

    internal async Task<ImmutableArray<ThesaurusDiagnostic>> GetDictionaryDiagnosticsAsync(CancellationToken cancellationToken) =>
        (await _services.GetRequiredService<IThesaurusProvider>().GetSnapshotAsync(cancellationToken)
            .ConfigureAwait(false)).Diagnostics;

    public static Task PreloadDictionariesAsync() => AppInitializer.PreloadDictionariesAsync();

    public static bool IsDatabaseInUse(Exception exception) => exception is DocumentDatabaseInUseException;

    internal Task<Fragment?> GetFragmentAsync(Guid documentId, int fragmentId, CancellationToken cancellationToken) =>
        _services.GetRequiredService<IDocumentIndexReader>().GetFragmentAsync(documentId, fragmentId, cancellationToken);

    public void Dispose() => _services.Dispose();
}
