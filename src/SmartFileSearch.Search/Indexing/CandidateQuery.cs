using System.Collections.Immutable;
using Lucene.Net.Index;
using Lucene.Net.Search;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Search.Analysis;
using LuceneQuery = Lucene.Net.Search.Query;

namespace SmartFileSearch.Search.Indexing;

internal static class CandidateQuery
{
    private const float TieBreaker = 0.1f;
    private const float HeadingBoost = 0.5f;
    private static readonly SearchOptions Defaults = new();
    private static readonly string[] MorphologyFields = [SearchFields.Stem, SearchFields.Lemma];

    public static LuceneQuery Build(ParsedQuery query, SearchMode mode, SearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        bool allowUnexpandedMorphology = options is null;
        options ??= Defaults;
        var result = new BooleanQuery(disableCoord: true);
        if (query.Concepts.IsEmpty)
        {
            return result;
        }

        foreach (Concept concept in query.Concepts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(BuildConcept(concept, mode, options, allowUnexpandedMorphology),
                mode == SearchMode.Exact ? Occur.MUST : Occur.SHOULD);
        }

        foreach (Concept exclusion in query.Exclusions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var excluded = new DisjunctionMaxQuery(0);
            foreach (string field in MorphologyFields.Prepend(SearchFields.Exact))
            {
                if (BuildForm(exclusion.Original, field, wholeOnly: exclusion.Kind == ConceptKind.Identifier) is { } form)
                {
                    excluded.Add(form);
                }
            }

            result.Add(excluded, Occur.MUST_NOT);
        }

        return result;
    }

    public static ImmutableArray<double> GetIdfWeights(
        IndexReader reader, ParsedQuery query, bool allowUnexpandedMorphology, CancellationToken cancellationToken)
    {
        int documentCount = Math.Max(1, reader.NumDocs);
        var weights = ImmutableArray.CreateBuilder<double>(query.Concepts.Length);
        foreach (Concept concept in query.Concepts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var literalForms = concept.Expansions.Where(form => form.Kind is MatchKind.Exact or MatchKind.Phrase)
                .Select(form => form.Term).DefaultIfEmpty(concept.Original);
            var terms = literalForms.SelectMany(form => TextAnalyzer.Analyze(form, SearchFields.Exact))
                .Select(token => new Term(SearchFields.Exact, token.Term));
            var morphology = MorphologyWeights(concept);
            bool useAll = (allowUnexpandedMorphology && morphology.Count == 0) ||
                (IsMultiword(TextAnalyzer.Analyze(concept.Original, SearchFields.Exact)) &&
                 morphology.ContainsKey(concept.Original));
            foreach (string field in MorphologyFields)
            {
                var analyzed = TextAnalyzer.Analyze(concept.Original, field);
                terms = terms.Concat(analyzed.Where(token => useAll || morphology.ContainsKey(token.Term))
                    .Select(token => new Term(field, token.Term)));
            }

            double weight = terms.Distinct()
                .Select(term => Idf(documentCount, Math.Clamp(reader.DocFreq(term), 1, documentCount)))
                .DefaultIfEmpty(Idf(documentCount, 1))
                .Max();
            weights.Add(weight);
        }

        return weights.MoveToImmutable();
    }

    private static double Idf(int documentCount, int frequency) =>
        Math.Log(1 + (documentCount - frequency + 0.5) / (frequency + 0.5));

    private static DisjunctionMaxQuery BuildConcept(
        Concept concept, SearchMode mode, SearchOptions options, bool allowUnexpandedMorphology)
    {
        var forms = new List<(LuceneQuery Form, float Boost)>();
        var indexes = new Dictionary<LuceneQuery, int>();
        bool smart = mode == SearchMode.Smart;
        var exactTokens = TextAnalyzer.Analyze(concept.Original, SearchFields.Exact);
        bool multiword = IsMultiword(exactTokens);
        bool identifier = concept.Kind == ConceptKind.Identifier;
        bool phrase = concept.Kind == ConceptKind.Phrase;
        var literalKind = phrase ? MatchKind.Phrase : MatchKind.Exact;
        double literalWeight = concept.Expansions.FirstOrDefault(expansion => expansion.Kind == literalKind)?.Weight
            ?? options.GetMatchWeight(literalKind);

        AddInField(concept.Original, smart && multiword && !identifier ? SearchFields.Lemma : SearchFields.Exact,
            literalWeight, wholeOnly: identifier);

        string canonical = string.Join(' ', exactTokens.DistinctBy(token => token.Position).Select(token => token.Term));
        foreach (var literal in concept.Expansions.Where(expansion => expansion.Kind == literalKind &&
                     expansion.Term != canonical && expansion.Term != concept.Original))
        {
            string field = smart && !identifier && IsMultiword(TextAnalyzer.Analyze(literal.Term, SearchFields.Exact))
                ? SearchFields.Lemma : SearchFields.Exact;
            AddInField(literal.Term, field, literal.Weight, wholeOnly: identifier);
        }

        if (!identifier && (smart || !phrase))
        {
            AddMorphology();
        }

        if (smart)
        {
            foreach (var expansion in concept.Expansions)
            {
                switch (expansion.Kind)
                {
                    case MatchKind.Partial:
                        Add(new TermQuery(new Term(SearchFields.Ngram, expansion.Term)), expansion.Weight);
                        break;
                    case MatchKind.Synonym or MatchKind.Abbreviation or MatchKind.Translation or MatchKind.Related or MatchKind.Typo:
                        AddExpandedForm(expansion);
                        break;
                }
            }
        }

        var disjunction = new DisjunctionMaxQuery(TieBreaker);
        foreach (var (form, boost) in forms)
        {
            form.Boost = boost;
            disjunction.Add(form);
        }

        return disjunction;

        void AddMorphology()
        {
            var expansions = MorphologyWeights(concept);
            bool useOriginal = (allowUnexpandedMorphology && expansions.Count == 0) ||
                (multiword && expansions.ContainsKey(concept.Original));
            foreach (string field in MorphologyFields)
            {
                if (useOriginal)
                {
                    AddInField(concept.Original, field,
                        expansions.GetValueOrDefault(concept.Original, options.MorphologicalWeight));
                    continue;
                }

                foreach (var token in TextAnalyzer.Analyze(concept.Original, field))
                {
                    if (expansions.TryGetValue(token.Term, out double weight))
                    {
                        AddInField(token.Term, field, weight, analyzed: true);
                    }
                }
            }
        }

        void AddExpandedForm(QueryExpansion expansion)
        {
            double weight = expansion.Kind == MatchKind.Typo
                ? expansion.Weight
                : options.GetMatchWeight(expansion.Kind) * expansion.Weight;
            var tokens = TextAnalyzer.Analyze(expansion.Term, SearchFields.Exact);
            if (tokens.Count == 0)
            {
                return;
            }

            if (tokens[^1].Position == tokens[0].Position)
            {
                AddInField(expansion.Term, SearchFields.Exact, weight);
                foreach (string field in MorphologyFields)
                {
                    AddInField(expansion.Term, field, weight * options.MorphologicalWeight);
                }
            }
            else
            {
                AddInField(expansion.Term, SearchFields.Lemma, weight);
            }
        }

        void AddInField(string term, string field, double weight, bool wholeOnly = false, bool analyzed = false)
        {
            Add(analyzed ? new TermQuery(new Term(field, term)) : BuildForm(term, field, wholeOnly), weight);
            if (!smart || field == SearchFields.Stem)
            {
                return;
            }

            string heading = field == SearchFields.Lemma ? SearchFields.HeadingLemma : SearchFields.Heading;
            Add(analyzed ? new TermQuery(new Term(heading, term)) : BuildForm(term, heading, wholeOnly),
                weight * HeadingBoost);
        }

        void Add(LuceneQuery? form, double boost)
        {
            if (form is null)
            {
                return;
            }

            if (indexes.TryGetValue(form, out int index))
            {
                if (boost > forms[index].Boost)
                {
                    forms[index] = (form, (float)boost);
                }
            }
            else
            {
                indexes.Add(form, forms.Count);
                forms.Add((form, (float)boost));
            }
        }
    }

    private static Dictionary<string, double> MorphologyWeights(Concept concept) => concept.Expansions
        .Where(expansion => expansion.Kind == MatchKind.Morphological)
        .GroupBy(expansion => expansion.Term, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.Max(expansion => expansion.Weight), StringComparer.Ordinal);

    private static bool IsMultiword(IReadOnlyList<AnalyzedToken> tokens) =>
        tokens.Count > 1 && tokens[^1].Position > tokens[0].Position;

    private static LuceneQuery? BuildForm(string text, string field, bool wholeOnly)
    {
        var positions = TextAnalyzer.Analyze(text, field)
            .GroupBy(token => token.Position)
            .Select(position => (Position: position.Key, Terms: (wholeOnly ? position.Take(1) : position)
                .Select(token => new Term(field, token.Term)).Distinct().ToArray()))
            .ToArray();

        if (positions.Length == 0)
        {
            return null;
        }

        if (positions.Length == 1)
        {
            var terms = positions[0].Terms;
            return terms.Length == 1
                ? new TermQuery(terms[0])
                : new DisjunctionMaxQuery([.. terms.Select(term => new TermQuery(term))], 0);
        }

        int start = positions[0].Position;
        if (positions.All(position => position.Terms.Length == 1))
        {
            var phrase = new PhraseQuery { Slop = 0 };
            foreach (var position in positions)
            {
                phrase.Add(position.Terms[0], position.Position - start);
            }

            return phrase;
        }

        var alternatives = new MultiPhraseQuery { Slop = 0 };
        foreach (var position in positions)
        {
            alternatives.Add(position.Terms, position.Position - start);
        }

        return alternatives;
    }
}
