using System.Collections.Immutable;
using Lucene.Net.Index;
using Lucene.Net.Search;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Search.Analysis;

namespace SmartFileSearch.Search.Indexing;

internal static class CandidateQuery
{
    public static Query Build(ParsedQuery query, SearchMode mode)
    {
        var result = new BooleanQuery();
        foreach (Concept concept in query.Concepts)
        {
            result.Add(BuildConcept(concept, mode), mode == SearchMode.Exact ? Occur.MUST : Occur.SHOULD);
        }

        foreach (Concept exclusion in query.Exclusions)
        {
            result.Add(BuildConcept(exclusion, SearchMode.Exact), Occur.MUST_NOT);
        }

        return result;
    }

    public static ImmutableArray<double> GetIdfWeights(
        IndexReader reader, ParsedQuery query, CancellationToken cancellationToken)
    {
        int documentCount = Math.Max(1, reader.NumDocs);
        var weights = ImmutableArray.CreateBuilder<double>(query.Concepts.Length);
        foreach (Concept concept in query.Concepts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IEnumerable<Term> terms = concept.Expansions
                .Where(expansion => expansion.Kind is MatchKind.Exact or MatchKind.Morphological)
                .SelectMany(expansion => AnalyzeTerms(expansion.Term,
                    expansion.Kind == MatchKind.Exact ? SearchFields.Exact : SearchFields.Lemma));
            if (!concept.Expansions.Any(expansion => expansion.Kind is MatchKind.Exact or MatchKind.Morphological))
            {
                terms = AnalyzeTerms(concept.Original, SearchFields.Exact)
                    .Concat(AnalyzeTerms(concept.Original, SearchFields.Lemma));
            }

            double weight = terms.Select(term => Idf(documentCount, Math.Max(1, reader.DocFreq(term))))
                .DefaultIfEmpty(Idf(documentCount, 1))
                .Max();
            weights.Add(weight);
        }

        return weights.MoveToImmutable();
    }

    private static double Idf(int documentCount, int frequency) =>
        Math.Log(1 + (documentCount - frequency + 0.5) / (frequency + 0.5));

    private static BooleanQuery BuildConcept(Concept concept, SearchMode mode)
    {
        var result = new BooleanQuery(disableCoord: true);
        var queries = new HashSet<Query>();
        AddForm(concept.Original, SearchFields.Exact);
        if (concept.Kind != ConceptKind.Phrase)
        {
            AddForm(concept.Original, SearchFields.Lemma);
        }

        foreach (QueryExpansion expansion in concept.Expansions)
        {
            if (mode == SearchMode.Exact &&
                (expansion.Kind is not (MatchKind.Exact or MatchKind.Morphological) ||
                 (concept.Kind == ConceptKind.Phrase && expansion.Kind != MatchKind.Exact)))
            {
                continue;
            }

            AddForm(expansion.Term, SearchFields.Exact);
            if (concept.Kind != ConceptKind.Phrase || mode == SearchMode.Smart)
            {
                AddForm(expansion.Term, SearchFields.Lemma);
            }
        }

        return result;

        void AddForm(string text, string field)
        {
            Term[][] positions = TextAnalyzer.Analyze(text, field)
                .GroupBy(token => token.Position)
                .Select(position => position.Select(token => new Term(field, token.Term)).Distinct().ToArray())
                .ToArray();
            if (positions.Length == 0)
            {
                return;
            }

            if (positions.Length == 1)
            {
                foreach (Term term in positions[0])
                {
                    Add(new TermQuery(term));
                }

                return;
            }

            var phrase = new MultiPhraseQuery();
            foreach (Term[] alternatives in positions)
            {
                phrase.Add(alternatives);
            }

            Add(phrase);
        }

        void Add(Query form)
        {
            if (queries.Add(form))
            {
                result.Add(form, Occur.SHOULD);
            }
        }
    }

    private static IEnumerable<Term> AnalyzeTerms(string text, string field) =>
        TextAnalyzer.Analyze(text, field).Select(token => new Term(field, token.Term)).Distinct();
}
