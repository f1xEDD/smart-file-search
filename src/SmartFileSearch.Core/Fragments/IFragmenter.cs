using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Options;

namespace SmartFileSearch.Core.Fragments;

/// <summary>Groups a stream of document blocks into indexable fragments.</summary>
public interface IFragmenter
{
    /// <summary>Streams fragments for the specified document, in source order.</summary>
    IAsyncEnumerable<Fragment> FragmentAsync(
        Guid documentId, IAsyncEnumerable<Block> blocks, ChunkingOptions options, CancellationToken cancellationToken);
}
