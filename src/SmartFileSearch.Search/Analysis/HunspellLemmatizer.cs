using System.Diagnostics.CodeAnalysis;
using Lucene.Net.Analysis;
using Lucene.Net.Analysis.Hunspell;
using Lucene.Net.Analysis.TokenAttributes;

namespace SmartFileSearch.Search.Analysis;

[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The reused Lucene filter and its in-memory token source hold no resources to release.")]
internal sealed class HunspellLemmatizer
{
    public const int MaxVariants = 8;

    private readonly SingleTermStream _source = new();
    private readonly HunspellStemFilter _filter;

    public HunspellLemmatizer(TokenLanguage language)
    {
        _filter = new HunspellStemFilter(_source, AnalysisDictionaries.GetHunspell(language));
    }

    public void GetLemmas(ICharTermAttribute term, List<string> variants)
    {
        _filter.Reset();
        _source.SetTerm(term);

        if (_filter.IncrementToken() && _source.Term.WasReplaced)
        {
            do
            {
                string lemma = TokenText.Normalize(_source.Term.ToString());
                if (lemma.Length is > 0 and <= TokenText.MaxTokenLength)
                {
                    variants.Add(lemma);
                }
            }
            while (_filter.IncrementToken());
        }

        _filter.End();
        if (variants.Count > 1)
        {
            variants.Sort(StringComparer.Ordinal);
            int count = 1;
            for (int i = 1; i < variants.Count && count < MaxVariants; i++)
            {
                if (!string.Equals(variants[i], variants[count - 1], StringComparison.Ordinal))
                {
                    variants[count++] = variants[i];
                }
            }

            variants.RemoveRange(count, variants.Count - count);
        }
    }

    private sealed class SingleTermStream : TokenStream
    {
        private bool _hasTerm;

        public SingleTermStream()
        {
            AddAttributeImpl(Term);
        }

        public HunspellTermAttribute Term { get; } = new();

        public void SetTerm(ICharTermAttribute term)
        {
            ClearAttributes();
            Term.CopyBuffer(term.Buffer, 0, term.Length);
            _hasTerm = true;
        }

        public override bool IncrementToken()
        {
            bool hasTerm = _hasTerm;
            _hasTerm = false;
            return hasTerm;
        }
    }

    private sealed class HunspellTermAttribute : CharTermAttribute, ICharTermAttribute
    {
        // Stemmer is internal in beta00018. The Hunspell buffer-write regression test guards
        // this distinction between a known unchanged lemma and an unknown word.
        public bool WasReplaced { get; private set; }

        ICharTermAttribute ICharTermAttribute.SetEmpty()
        {
            WasReplaced = true;
            return SetEmpty();
        }

        public override void Clear()
        {
            base.Clear();
            WasReplaced = false;
        }
    }
}
