using SmartFileSearch.Core.Fragments;

namespace SmartFileSearch.Core.Search;

/// <summary>Reads candidates and stored fragments from a document index.</summary>
public interface IDocumentIndexReader
{
    /// <summary>Selects candidates for a parsed query in the specified search mode.</summary>
    Task<IndexCandidates> FindCandidatesAsync(
        Guid documentId, ParsedQuery query, SearchMode mode, int maxCandidates, CancellationToken cancellationToken);

    /// <summary>Reads a fragment by ordinal or returns null if the fragment is absent.</summary>
    Task<Fragment?> GetFragmentAsync(Guid documentId, int fragmentId, CancellationToken cancellationToken);
}
