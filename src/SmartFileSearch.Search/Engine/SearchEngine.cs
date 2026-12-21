using System.Diagnostics;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Indexing;
using SmartFileSearch.Search.Query;
using SmartFileSearch.Search.Ranking;

namespace SmartFileSearch.Search.Engine;

/// <summary>Searches a local document index with the current thesaurus and ranking options.</summary>
public sealed class SearchEngine : ISearchEngine
{
    private readonly IThesaurusProvider _thesaurus;
    private readonly QueryPipeline _pipeline;
    private readonly FragmentRanker _ranker;

    public SearchEngine(LuceneDocumentIndex index, IThesaurusProvider thesaurus, SearchOptions? options = null,
        ChunkingOptions? chunking = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(thesaurus);
        options ??= new SearchOptions();
        _thesaurus = thesaurus;
        _pipeline = new QueryPipeline(index, options);
        _ranker = new FragmentRanker(options, chunking);
    }

    public async Task<SearchResponse> SearchAsync(Guid documentId, SearchQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        long start = Stopwatch.GetTimestamp();
        var thesaurus = await _thesaurus.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var (selection, parsingTime, expansionTime, candidateSelectionTime) = await _pipeline
            .SelectCandidatesWithTimingsAsync(documentId, query, thesaurus, cancellationToken).ConfigureAwait(false);
        var (results, rankingTime) = await Task.Run(() =>
        {
            long rankingStart = Stopwatch.GetTimestamp();
            return (_ranker.Rank(selection, query, cancellationToken), Stopwatch.GetElapsedTime(rankingStart));
        }, cancellationToken).ConfigureAwait(false);

        var diagnostics = new SearchDiagnostics(parsingTime, expansionTime, candidateSelectionTime,
            rankingTime, Stopwatch.GetElapsedTime(start));
        return new SearchResponse(results, results.IsEmpty, diagnostics, selection.Query.Notices)
        {
            PreviewQuery = selection.Query
        };
    }
}
