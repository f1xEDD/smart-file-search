using Lucene.Net.Analysis;
using Lucene.Net.Analysis.TokenAttributes;
using SmartFileSearch.Search.Analysis;

namespace SmartFileSearch.Search.Ranking;

/// <summary>Applies the index's morphology filter to the analyzer's exact tokens.</summary>
internal sealed class TokenMorphology : IDisposable
{
    private readonly WordForms _stems = new(useLemmas: false);
    private readonly WordForms _lemmas = new(useLemmas: true);

    public List<AnalyzedToken> Analyze(IReadOnlyList<AnalyzedToken> exact, bool useLemmas, CancellationToken cancellationToken)
    {
        WordForms forms = useLemmas ? _lemmas : _stems;
        var tokens = new List<AnalyzedToken>(exact.Count);
        foreach (var token in exact)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (token.Kind != TokenKind.Word || token.Language == TokenLanguage.None)
            {
                tokens.Add(token);
                continue;
            }

            foreach (string form in forms.Get(token.Term))
            {
                tokens.Add(token with { Term = form });
            }
        }

        return tokens;
    }

    public void Dispose()
    {
        _stems.Dispose();
        _lemmas.Dispose();
    }

    private sealed class WordForms : IDisposable
    {
        // The cache is local to one search worker. Keep it bounded for documents with many distinct words.
        private const int CacheLimit = 4096;
        private readonly Dictionary<string, string[]> _cache = new(StringComparer.Ordinal);
        private readonly SingleWordStream _source = new();
        private readonly MorphologyFilter _filter;

        public WordForms(bool useLemmas)
        {
            _filter = new MorphologyFilter(_source, useLemmas);
        }

        public string[] Get(string word)
        {
            if (_cache.TryGetValue(word, out string[]? cached))
            {
                return cached;
            }

            _filter.Reset();
            _source.Word = word;
            var result = new List<string>();
            while (_filter.IncrementToken())
            {
                result.Add(_source.Term.ToString());
            }

            _filter.End();
            string[] forms = [.. result];
            if (_cache.Count < CacheLimit)
            {
                _cache.Add(word, forms);
            }

            return forms;
        }

        public void Dispose() => _filter.Dispose();
    }

    private sealed class SingleWordStream : TokenStream
    {
        public SingleWordStream()
        {
            Term = AddAttribute<ICharTermAttribute>();
        }

        public string? Word { get; set; }
        public ICharTermAttribute Term { get; }

        public override bool IncrementToken()
        {
            if (Word is not { } word)
            {
                return false;
            }

            ClearAttributes();
            Term.Append(word);
            Word = null;
            return true;
        }
    }
}
