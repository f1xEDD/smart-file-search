using Lucene.Net.Analysis;
using Lucene.Net.Analysis.Hunspell;
using Lucene.Net.Analysis.TokenAttributes;

namespace SmartFileSearch.Search.Analysis;

internal sealed class HunspellLemmatizer : IDisposable
{
    private readonly SingleTermStream _source = new();
    private readonly HunspellStemFilter _filter;

    public HunspellLemmatizer(TokenLanguage language)
    {
        _filter = new HunspellStemFilter(_source, AnalysisDictionaries.GetHunspell(language));
    }

    public string? GetLemmas(ICharTermAttribute term, out string[] remaining)
    {
        _filter.Reset();
        _source.SetTerm(term);
        remaining = [];

        if (!_filter.IncrementToken() || !_source.Term.WasReplaced)
        {
            _filter.End();
            return null;
        }

        string? first = TokenText.Normalize(_source.Term.ToString());
        if (_filter.IncrementToken())
        {
            var variants = new SortedSet<string>(StringComparer.Ordinal) { first };
            do
            {
                variants.Add(TokenText.Normalize(_source.Term.ToString()));
            }
            while (_filter.IncrementToken());

            first = variants.Min;
            remaining = variants.Skip(1).ToArray();
        }

        _filter.End();
        return first;
    }

    public void Dispose() => _filter.Dispose();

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
        // Hunspell leaves an unknown term untouched and replaces a known term even if its lemma has the same text.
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
