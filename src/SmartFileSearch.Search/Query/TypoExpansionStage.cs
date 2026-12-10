using System.Text;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Util;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Search.Analysis;
using SmartFileSearch.Search.Indexing;

namespace SmartFileSearch.Search.Query;

internal sealed class TypoExpansionStage(LuceneDocumentIndex index, SearchOptions options) : IQueryExpansionStage
{
    private static readonly string[] Fields = [SearchFields.Exact, SearchFields.Stem, SearchFields.Lemma];
    public int Order => 2;

    public Task<ParsedQuery> ExpandAsync(ExpansionContext context, ParsedQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return context.Mode == SearchMode.Exact || query.Concepts.IsEmpty
            ? Task.FromResult(query)
            : Task.Run(() => index.WithSnapshotAsync(context.DocumentId,
                snapshot => Apply(context, query, snapshot.Reader, cancellationToken), cancellationToken), cancellationToken);
    }

    internal ParsedQuery Apply(ExpansionContext context, ParsedQuery query, IndexReader reader,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.Mode == SearchMode.Exact || MultiFields.GetTerms(reader, SearchFields.Exact) is not { } terms)
        {
            return query;
        }

        var suggestions = new Dictionary<string, IReadOnlyList<QueryExpansion>>(StringComparer.Ordinal);
        return QueryExpansionStage.Append(query, false, Expand, cancellationToken);

        IReadOnlyList<QueryExpansion> Expand(Concept concept)
        {
            if (concept.Kind != ConceptKind.Term)
            {
                return [];
            }

            var exact = TextAnalyzer.Analyze(concept.Original, SearchFields.Exact);
            if (exact.Count == 0 || exact[^1].Position != exact[0].Position)
            {
                return [];
            }

            string original = exact[0].Term;
            int length = original.EnumerateRunes().Count();
            int maxEdits = options.Typo.GetMaxEdits(length);
            if (maxEdits == 0)
            {
                return [];
            }

            if (!suggestions.TryGetValue(original, out var expansion))
            {
                expansion = Fields.Any(field => TextAnalyzer.Analyze(concept.Original, field)
                    .Any(token => reader.DocFreq(new Term(field, token.Term)) > 0))
                    ? []
                    : Suggest(terms, original, length, maxEdits, cancellationToken);
                suggestions.Add(original, expansion);
            }

            return expansion;
        }
    }

    private QueryExpansion[] Suggest(Terms terms, string original, int length, int maxEdits,
        CancellationToken cancellationToken)
    {
        // This is the automaton used by Lucene's DirectSpellChecker, without its prefix and score prefilters.
        var fuzzy = new FuzzyTermsEnum(terms, new AttributeSource(), new Term(SearchFields.Exact, original),
            maxEdits, prefixLength: 0, transpositions: true);
        var boost = fuzzy.Attributes.AddAttribute<IBoostAttribute>();
        var candidates = new List<Suggestion>();
        while (fuzzy.MoveNext())
        {
            cancellationToken.ThrowIfCancellationRequested();
            string candidate = fuzzy.Term.Utf8ToString();
            int shorterLength = Math.Min(length, candidate.EnumerateRunes().Count());
            int distance = (int)Math.Round((1f - boost.Boost) * shorterLength);
            candidates.Add(new Suggestion(candidate, distance, fuzzy.DocFreq));
        }

        return candidates.OrderBy(candidate => candidate.Distance)
            .ThenByDescending(candidate => candidate.Frequency)
            .ThenBy(candidate => candidate.Term, StringComparer.Ordinal)
            .Take(options.Typo.MaxCandidates)
            .Select(candidate => new QueryExpansion(candidate.Term, MatchKind.Typo, options.TypoWeight))
            .ToArray();
    }

    private readonly record struct Suggestion(string Term, int Distance, int Frequency);
}
