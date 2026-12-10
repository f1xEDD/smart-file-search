using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using SmartFileSearch.DocumentProcessing.FormatDetection;
using SmartFileSearch.Infrastructure.Storage;
using SmartFileSearch.Search.Indexing;

namespace SmartFileSearch.IntegrationTests.Indexing;

internal sealed class IndexTestLibrary : IDisposable
{
    private readonly DirectoryInfo _storage = Directory.CreateTempSubdirectory("sfs-index-");

    public IndexTestLibrary()
    {
        Paths = new StoragePaths(_storage.FullName);
        Registry = new SqliteDocumentRegistry(Paths);
        Index = new LuceneDocumentIndex(Paths.IndexesDirectory);
        Library = new DocumentLibrary(Registry, new DocumentFormatDetector(), Versions, Index);
    }

    public StoragePaths Paths { get; }
    public SqliteDocumentRegistry Registry { get; }
    public IndexVersionProvider Versions { get; } = new();
    public LuceneDocumentIndex Index { get; }
    public DocumentLibrary Library { get; }

    public string SourcePath => Path.Combine(Paths.DataDirectory, "source.txt");

    public async Task<DocumentRecord> OpenTextAsync(string text, CancellationToken cancellationToken)
    {
        await File.WriteAllTextAsync(SourcePath, text, cancellationToken);
        return await Library.OpenAsync(SourcePath, null, cancellationToken);
    }

    public async Task<DocumentRecord> PublishAsync(
        DocumentRecord document, IAsyncEnumerable<Fragment> fragments, CancellationToken cancellationToken)
    {
        await Library.UpdateAsync(document with { IndexState = IndexState.Building }, cancellationToken);
        IndexStats stats = await Index.BuildAsync(document, fragments, null, cancellationToken);
        var ready = document with
        {
            IndexState = IndexState.Ready,
            IndexSchemaVersion = Versions.IndexSchemaVersion,
            AnalyzerVersion = Versions.AnalyzerVersion,
            IndexedAtUtc = DateTimeOffset.UtcNow,
            Stats = stats
        };
        await Library.UpdateAsync(ready, cancellationToken);
        return ready;
    }

    public string StagePath(Guid documentId) => Paths.GetIndexDirectory(documentId) + ".building";

    public static ParsedQuery Query(string text) => new([new Concept(text, ConceptKind.Term, false, [])], []);

    public static async IAsyncEnumerable<Fragment> Fragments(Guid documentId, params string[] texts)
    {
        await Task.Yield();
        long offset = 0;
        for (int i = 0; i < texts.Length; i++)
        {
            long end = offset + texts[i].Length;
            yield return new Fragment(i, documentId, texts[i], new SectionPath([]), "",
                new SourceLocation(offset, end), i == 0 ? null : i - 1, i == texts.Length - 1 ? null : i + 1,
                texts[i].Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
            offset = end + 1;
        }
    }

    public void Dispose()
    {
        Index.Dispose();
        Registry.Dispose();
        _storage.Delete(recursive: true);
    }
}

internal sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
