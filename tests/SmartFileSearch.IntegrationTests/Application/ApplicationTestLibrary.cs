using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Application.Searching;
using SmartFileSearch.Infrastructure.Storage;

namespace SmartFileSearch.IntegrationTests.ApplicationServices;

internal sealed class ApplicationTestLibrary : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sfs-app-");

    public ApplicationTestLibrary(Action<IServiceCollection>? configure = null) =>
        Services = CreateRestartedProvider(configure);

    public ServiceProvider CreateRestartedProvider(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection().AddSmartFileSearch(new SmartFileSearchOptions(_directory.FullName));
        configure?.Invoke(services);
        return services.BuildServiceProvider(validateScopes: true);
    }

    public ServiceProvider Services { get; }
    public StoragePaths Paths => Services.GetRequiredService<StoragePaths>();
    public IIndexingService Indexing => Services.GetRequiredService<IIndexingService>();
    public IDocumentService Documents => Services.GetRequiredService<IDocumentService>();
    public ISearchService Search => Services.GetRequiredService<ISearchService>();

    public async Task<string> WriteTextAsync(string name, string text, CancellationToken cancellationToken)
    {
        string path = Path.Combine(Paths.DataDirectory, name);
        await File.WriteAllTextAsync(path, text, cancellationToken);
        return path;
    }

    public void Dispose()
    {
        Services.Dispose();
        _directory.Delete(recursive: true);
    }
}
