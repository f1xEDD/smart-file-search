using Lucene.Net.Analysis;
using Lucene.Net.Analysis.Miscellaneous;
using Lucene.Net.Analysis.NGram;
using Lucene.Net.Util;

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
            SearchFields.Ngram => new NGramTokenFilter(
                LuceneVersion.LUCENE_48,
                new CodepointCountFilter(LuceneVersion.LUCENE_48, tokenizer, 6, int.MaxValue),
                3,
                5),
            _ => throw new ArgumentException($"Unknown analysis field '{fieldName}'.", nameof(fieldName))
        };
        return new TokenStreamComponents(tokenizer, stream);
    }
}
