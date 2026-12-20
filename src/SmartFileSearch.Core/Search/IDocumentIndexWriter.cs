using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Fragments;

namespace SmartFileSearch.Core.Search;

/// <summary>Builds and publishes a persistent index for one document.</summary>
public interface IDocumentIndexWriter
{
    /// <summary>Consumes the fragments and atomically publishes the completed index.</summary>
    /// <remarks>Checks the source size and modification time against the document record before publication.</remarks>
    Task<IndexStats> BuildAsync(
        DocumentRecord document,
        IAsyncEnumerable<Fragment> fragments,
        IProgress<IndexingProgress>? progress,
        CancellationToken cancellationToken);

    internal Task<IndexStats> BuildAsync(DocumentRecord document, string localPath, IAsyncEnumerable<Fragment> fragments,
        IProgress<IndexingProgress>? progress, CancellationToken cancellationToken) =>
        BuildAsync(document with { FilePath = localPath }, fragments, progress, cancellationToken);
}
