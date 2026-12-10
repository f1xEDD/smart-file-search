using Lucene.Net.Analysis;

namespace SmartFileSearch.Search.Analysis;

/// <summary>Creates the Lucene token stream used for indexing and re-analysis of each search field.</summary>
public sealed class SearchAnalyzer() : Analyzer(PER_FIELD_REUSE_STRATEGY)
{
    protected override TokenStreamComponents CreateComponents(string fieldName, TextReader reader)
    {
        var tokenizer = new SearchTokenizer(reader);
        TokenStream stream = fieldName switch
        {
            SearchFields.Exact or SearchFields.Heading => tokenizer,
            SearchFields.Stem => new MorphologyFilter(tokenizer, useLemmas: false),
            SearchFields.Lemma or SearchFields.HeadingLemma => new MorphologyFilter(tokenizer, useLemmas: true),
            SearchFields.Ngram => new SearchNgramFilter(tokenizer),
            _ => throw new ArgumentException($"Unknown analysis field '{fieldName}'.", nameof(fieldName))
        };
        return new TokenStreamComponents(tokenizer, stream);
    }
}
