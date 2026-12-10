namespace SmartFileSearch.Core.Search;

/// <summary>Runs a search within one previously indexed document.</summary>
public interface ISearchEngine
{
    /// <summary>Searches the document and returns ranked excerpts with diagnostics.</summary>
    Task<SearchResponse> SearchAsync(Guid documentId, SearchQuery query, CancellationToken cancellationToken);
}
