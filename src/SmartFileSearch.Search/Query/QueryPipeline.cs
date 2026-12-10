using System.Collections.Immutable;
using System.Diagnostics;
using Lucene.Net.Index;
using Lucene.Net.Search;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Indexing;

namespace SmartFileSearch.Search.Query;

/// <summary>Parses, expands and selects candidates with one thesaurus and one index generation per query.</summary>
public sealed class QueryPipeline
{
    private readonly LuceneDocumentIndex _index;
    private readonly SearchOptions _options;
    private readonly QueryParser _parser;
    private readonly MorphologyExpansionStage _morphology;
    private readonly TypoExpansionStage _typo;
    private readonly ThesaurusExpansionStage _thesaurus = new();
    private readonly PartialExpansionStage _partial;

    public QueryPipeline(LuceneDocumentIndex index, SearchOptions? options = null)
    {
        _index = index;
        _options = options ?? new SearchOptions();
        _parser = new QueryParser(_options);
        _morphology = new MorphologyExpansionStage(_options);
        _typo = new TypoExpansionStage(index, _options);
        _partial = new PartialExpansionStage(_options);
    }

    public async Task<QueryCandidateSelection> SelectCandidatesAsync(Guid documentId, SearchQuery query,
        ThesaurusSnapshot thesaurus, CancellationToken cancellationToken) =>
        (await SelectCandidatesWithTimingsAsync(documentId, query, thesaurus, cancellationToken)
            .ConfigureAwait(false)).Selection;

    internal Task<(QueryCandidateSelection Selection, TimeSpan Parsing, TimeSpan Expansion, TimeSpan CandidateSelection)>
        SelectCandidatesWithTimingsAsync(Guid documentId, SearchQuery query,
        ThesaurusSnapshot thesaurus, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            long parsingStart = Stopwatch.GetTimestamp();
            var parsed = _parser.Parse(query, thesaurus, cancellationToken);
            if (query.Mode == SearchMode.Smart && parsed.Notices.Any(notice => notice.Code == QueryNoticeCode.StopWordsOnly))
            {
                ParsedQuery fallback = _parser.Parse(query, thesaurus, includeStopWords: true, cancellationToken);
                var notices = parsed.Notices.ToBuilder();
                foreach (var notice in fallback.Notices)
                {
                    if (!notices.Any(existing => existing.Code == notice.Code &&
                        existing.Args.SequenceEqual(notice.Args, StringComparer.Ordinal)))
                    {
                        notices.Add(notice);
                    }
                }

                parsed = fallback with { Notices = notices.ToImmutable() };
            }

            var markers = QueryNegation.GetLemmas(thesaurus, cancellationToken);
            TimeSpan parsingTime = Stopwatch.GetElapsedTime(parsingStart);
            if (parsed.Concepts.IsEmpty)
            {
                return (new QueryCandidateSelection(parsed, new IndexCandidates([], []), markers),
                    parsingTime, TimeSpan.Zero, TimeSpan.Zero);
            }

            var context = new ExpansionContext(documentId, query.Mode, thesaurus);
            long snapshotStart = Stopwatch.GetTimestamp();
            return await _index.WithSnapshotAsync(documentId, snapshot =>
            {
                long expansionStart = Stopwatch.GetTimestamp();
                ParsedQuery expanded = Expand(context, parsed, snapshot.Reader, cancellationToken);
                long selectionStart = Stopwatch.GetTimestamp();
                IndexCandidates candidates = LuceneDocumentIndex.SelectCandidates(snapshot, documentId, expanded,
                    query.Mode, _options.CandidateCount, _options, cancellationToken);
                var selection = new QueryCandidateSelection(expanded, candidates, markers);
                double unmatchedWeight = _options.Ranking.UnmatchedConceptWeight;
                if (unmatchedWeight != 1 && !candidates.Candidates.IsEmpty)
                {
                    selection = selection with { CoverageWeightTotal = GetCoverageWeightTotal(snapshot.Searcher, expanded,
                        query.Mode, candidates.ConceptIdfWeights, unmatchedWeight, cancellationToken) };
                }

                return (selection, parsingTime,
                    Stopwatch.GetElapsedTime(expansionStart, selectionStart),
                    Stopwatch.GetElapsedTime(snapshotStart, expansionStart) + Stopwatch.GetElapsedTime(selectionStart));
            }, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    private double GetCoverageWeightTotal(IndexSearcher searcher, ParsedQuery query, SearchMode mode,
        ImmutableArray<double> weights, double unmatchedWeight, CancellationToken cancellationToken)
    {
        double total = 0;
        for (int i = 0; i < query.Concepts.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Inspect the whole index, independent of the top-N limit and of other concepts or exclusions.
            var conceptQuery = CandidateQuery.Build(new ParsedQuery([query.Concepts[i]], []), mode, _options, cancellationToken);
            bool present = searcher.Search(conceptQuery, 1).TotalHits > 0;
            total += weights[i] * (present ? 1 : unmatchedWeight);
        }

        return total;
    }

    internal ParsedQuery Expand(ExpansionContext context, ParsedQuery parsed, IndexReader? reader,
        CancellationToken cancellationToken)
    {
        ParsedQuery expanded = _morphology.Apply(context, parsed, cancellationToken);
        if (context.Mode == SearchMode.Smart && HasOptionalExpansionBudget(expanded.Concepts))
        {
            if (reader is not null)
            {
                expanded = _typo.Apply(context, expanded, reader, cancellationToken);
            }

            expanded = _thesaurus.Apply(context, expanded, cancellationToken);
            expanded = _partial.Apply(context, expanded, cancellationToken);
        }

        return ApplyLimits(expanded, cancellationToken);
    }

    private bool HasOptionalExpansionBudget(ImmutableArray<Concept> concepts)
    {
        // Skip optional stages only when their expansions would all be dropped by the limits.
        int remaining = _options.MaxExpansionsPerQuery;
        bool anyConceptHasRoom = false;
        foreach (var concept in concepts)
        {
            int required = concept.Expansions.Where(IsRequired).DistinctBy(expansion => (expansion.Term, expansion.Kind)).Count();
            remaining -= required;
            if (remaining <= 0)
            {
                return false;
            }

            anyConceptHasRoom |= required < _options.MaxExpansionsPerConcept;
        }

        return anyConceptHasRoom;
    }

    private ParsedQuery ApplyLimits(ParsedQuery query, CancellationToken cancellationToken)
    {
        var required = new QueryExpansion[query.Concepts.Length][];
        var perConcept = new List<(int ConceptIndex, QueryExpansion Expansion)>();
        int requiredCount = 0;
        for (int i = 0; i < query.Concepts.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ordered = SortUnique(query.Concepts[i].Expansions).ToArray();
            required[i] = ordered.Where(IsRequired).ToArray();
            requiredCount += required[i].Length;
            perConcept.AddRange(ordered.Where(expansion => !IsRequired(expansion))
                .Take(Math.Max(0, _options.MaxExpansionsPerConcept - required[i].Length))
                .Select(expansion => (i, expansion)));
        }

        // Required forms stay even when they alone exceed the configured budgets.
        var retained = perConcept.OrderByDescending(item => item.Expansion.Weight)
            .ThenBy(item => item.Expansion.Kind)
            .ThenBy(item => item.Expansion.Term, StringComparer.Ordinal)
            .Take(Math.Max(0, _options.MaxExpansionsPerQuery - requiredCount))
            .ToLookup(item => item.ConceptIndex, item => item.Expansion);
        var notices = query.Notices.ToBuilder();
        var reportedTypos = new HashSet<(string Original, string Correction)>();
        var result = ImmutableArray.CreateBuilder<Concept>(query.Concepts.Length);
        for (int i = 0; i < query.Concepts.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var concept = query.Concepts[i] with { Expansions = [.. Sort(required[i].Concat(retained[i]))] };
            foreach (var correction in concept.Expansions.Where(expansion => expansion.Kind == MatchKind.Typo))
            {
                if (reportedTypos.Add((concept.Original, correction.Term)))
                {
                    notices.Add(new QueryNotice(QueryNoticeCode.TypoCorrected, [concept.Original, correction.Term]));
                }
            }

            result.Add(concept);
        }

        return new ParsedQuery(result.MoveToImmutable(),
            [.. query.Exclusions.Select(exclusion => exclusion with { Expansions = [.. SortUnique(exclusion.Expansions)] })],
            notices.ToImmutable());
    }

    private static bool IsRequired(QueryExpansion expansion) =>
        expansion.Kind is MatchKind.Exact or MatchKind.Phrase or MatchKind.Morphological;

    private static IEnumerable<QueryExpansion> SortUnique(IEnumerable<QueryExpansion> expansions) =>
        Sort(expansions).DistinctBy(expansion => (expansion.Term, expansion.Kind));

    private static IOrderedEnumerable<QueryExpansion> Sort(IEnumerable<QueryExpansion> expansions) =>
        expansions.OrderByDescending(expansion => expansion.Weight)
            .ThenBy(expansion => expansion.Kind)
            .ThenBy(expansion => expansion.Term, StringComparer.Ordinal);
}
