using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Answers;
using SmartFileSearch.Application.Answers;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.History;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.DocumentProcessing.Docx;
using SmartFileSearch.DocumentProcessing.FormatDetection;
using SmartFileSearch.DocumentProcessing.Fragmentation;
using SmartFileSearch.DocumentProcessing.Markdown;
using SmartFileSearch.DocumentProcessing.Pdf;
using SmartFileSearch.DocumentProcessing.Text;
using SmartFileSearch.Infrastructure.Storage;
using SmartFileSearch.Search.Analysis;
using SmartFileSearch.Search.Engine;
using SmartFileSearch.Search.Indexing;
using SmartFileSearch.Search.Thesaurus;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("sfs")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("SmartFileSearch.IntegrationTests")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("SmartFileSearch.UnitTests")]

namespace SmartFileSearch.Application;

public sealed record SmartFileSearchOptions
{
    public SmartFileSearchOptions(string? dataDirectory = null) =>
        DataDirectory = new StoragePaths(dataDirectory).DataDirectory;

    public string DataDirectory { get; init; }
    public string? AnswerModelPath { get; init; }
    public bool AnswerCpuOnly { get; init; }
    public long AnswerModelMinimumBytes { get; init; } = 1L << 30;
    public long AnswerModelMaximumBytes { get; init; } = 8L << 30;
    public string? EmbeddingModelPath { get; init; }
    public string? RerankModelPath { get; init; }
    public bool EmbeddingCpuOnly { get; init; }
    public bool RepairVectors { get; init; } = true;
    public bool EnableSemanticSearch { get; init; } = true;
}

public static class SmartFileSearchServices
{
    public static IServiceCollection AddSmartFileSearch(this IServiceCollection services, SmartFileSearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.AddSingleton(options);
        services.AddSingleton(new StoragePaths(options.DataDirectory));
        services.AddSingleton<SqliteDocumentRegistry>();
        services.AddSingleton<IQueryHistory, SqliteQueryHistory>();
        services.AddSingleton<ISettingsStore>(provider => new JsonSettingsStore(provider.GetRequiredService<StoragePaths>()));
        services.AddSingleton<IIndexVersionProvider, IndexVersionProvider>();
        services.AddSingleton<IDocumentFormatDetector, DocumentFormatDetector>();
        services.AddSingleton<IDocumentExtractor, PdfDocumentExtractor>();
        services.AddSingleton<IDocumentExtractor, DocxDocumentExtractor>();
        services.AddSingleton<IDocumentExtractor, TxtDocumentExtractor>();
        services.AddSingleton<IDocumentExtractor, MarkdownDocumentExtractor>();
        services.AddSingleton<IFragmenter, HierarchicalFragmenter>();
        services.AddSingleton<IIndexVolumeSpace, DriveIndexVolumeSpace>();
        services.AddSingleton(provider => new LuceneDocumentIndex(provider.GetRequiredService<StoragePaths>().IndexesDirectory));
        services.AddSingleton<IDocumentIndexReader>(provider => provider.GetRequiredService<LuceneDocumentIndex>());
        services.AddSingleton<IDocumentIndexWriter>(provider => provider.GetRequiredService<LuceneDocumentIndex>());
        services.AddSingleton<IThesaurusProvider>(provider => CreateThesaurus(provider.GetRequiredService<StoragePaths>()));
        services.AddSingleton<IDictionaryService, DictionaryService>();
        services.AddSingleton<SearchEngine>();
        services.AddSingleton<IEmbeddingGenerator>(_ => new LlamaEmbeddingGenerator(
            new EmbeddingModelOptions(options.EmbeddingModelPath ?? ResolveModel(EmbeddingModelOptions.DefaultFileName), options.EmbeddingCpuOnly), LocalPath.Resolve, TimeProvider.System));
        if (options.RerankModelPath is { } rerankPath)
        {
            services.AddSingleton(_ => new LlamaReranker(new(rerankPath, options.EmbeddingCpuOnly),
                LocalPath.Resolve, TimeProvider.System));
        }

        services.AddSingleton<SemanticIndex>();
        services.AddSingleton<ISearchEngine>(provider => options.EnableSemanticSearch
            ? new HybridSearchEngine(provider.GetRequiredService<SearchEngine>(), provider.GetRequiredService<SemanticIndex>(),
                provider.GetRequiredService<IEmbeddingGenerator>(), provider.GetRequiredService<LuceneDocumentIndex>(),
                provider.GetRequiredService<IThesaurusProvider>(), provider.GetService<LlamaReranker>())
            : provider.GetRequiredService<SearchEngine>());
        services.AddSingleton<DocumentLibrary>();
        services.AddSingleton<IDocumentLibrary>(provider => provider.GetRequiredService<DocumentLibrary>());
        services.AddSingleton<DocumentIndexingService>();
        services.AddSingleton<IIndexingService>(provider => provider.GetRequiredService<DocumentIndexingService>());
        services.AddSingleton<ISearchService, SearchService>();
        services.AddSingleton<IFragmentService, FragmentService>();
        services.AddSingleton<IAnswerGenerator>(_ => new LlamaAnswerGenerator(
            new AnswerModelOptions(options.AnswerModelPath ??
                ResolveModel(AnswerModelOptions.DefaultFileName), options.AnswerCpuOnly,
                options.AnswerModelMinimumBytes, options.AnswerModelMaximumBytes),
            LocalPath.Resolve, TimeProvider.System));
        services.AddSingleton<IAnswerService>(provider => new AnswerService(provider.GetRequiredService<ISearchService>(),
            provider.GetRequiredService<IFragmentService>(), provider.GetRequiredService<ISettingsStore>(),
            provider.GetRequiredService<IAnswerGenerator>(), TimeProvider.System));
        services.AddSingleton<IDocumentService, DocumentService>();
        services.AddSingleton<IAppInitializer, AppInitializer>();
        return services;
    }

    private static string ResolveModel(string name) => ResolveModel(name, AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify));

    internal static string ResolveModel(string name, string application, string userData)
    {
        string local = Path.Combine(userData, "SmartFileSearch", "models", name);
        return File.Exists(local) ? local : Path.Combine(application, "models", name);
    }

    private static FileThesaurusProvider CreateThesaurus(StoragePaths paths)
    {
        var dictionaries = new DirectoryInfo(paths.UserDictionariesDirectory);
        return new FileThesaurusProvider(
            Path.Combine(AppContext.BaseDirectory, "dictionaries", "thesaurus", "demo-payments.json"),
            dictionaries.Exists
                ? dictionaries.EnumerateFiles("*.json")
                    .OrderBy(file => file.Name, StringComparer.Ordinal)
                    .Select(file => (file.FullName, true))
                : []);
    }
}

public interface IAppInitializer
{
    Task InitializeAsync(CancellationToken cancellationToken);
}

internal sealed class AppInitializer(DocumentLibrary library, ISettingsStore settings, StoragePaths paths) : IAppInitializer
{
    private readonly object _gate = new();
    private Task? _initialization;
    private static readonly Lazy<Task> DictionaryPreload = new(() => Task.Run(AnalysisDictionaries.Preload));

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_initialization is null || _initialization.IsCanceled || _initialization.IsFaulted)
            {
                _initialization = Task.Run(async () =>
                {
                    Preview.PreviewScratch.Cleanup(paths.DataDirectory);
                    await library.RecoverInterruptedBuildsAsync(CancellationToken.None).ConfigureAwait(false);
                    await settings.LoadAsync(CancellationToken.None).ConfigureAwait(false);
                    _ = PreloadDictionariesAsync();
                }, CancellationToken.None);
            }

            return _initialization.WaitAsync(cancellationToken);
        }
    }

    internal static Task PreloadDictionariesAsync() => DictionaryPreload.Value;
}
