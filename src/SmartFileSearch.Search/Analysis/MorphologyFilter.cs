using Lucene.Net.Analysis;
using Lucene.Net.Analysis.TokenAttributes;
using Lucene.Net.Tartarus.Snowball;
using Lucene.Net.Tartarus.Snowball.Ext;
using Lucene.Net.Util;

namespace SmartFileSearch.Search.Analysis;

internal sealed class MorphologyFilter : TokenFilter
{
    private readonly ICharTermAttribute _term;
    private readonly IPositionIncrementAttribute _position;
    private readonly IKeywordAttribute _keyword;
    private readonly bool _useLemmas;
    private readonly RussianStemmer _russianStem = new();
    private readonly EnglishStemmer _englishStem = new();
    private HunspellLemmatizer? _russianLemma;
    private HunspellLemmatizer? _englishLemma;
    private AttributeSource.State? _lemmaState;
    private string[] _lemmas = [];
    private int _nextLemma;

    public MorphologyFilter(TokenStream input, bool useLemmas) : base(input)
    {
        _useLemmas = useLemmas;
        _term = AddAttribute<ICharTermAttribute>();
        _position = AddAttribute<IPositionIncrementAttribute>();
        _keyword = AddAttribute<IKeywordAttribute>();
    }

    public override void Reset()
    {
        base.Reset();
        ClearLemmas();
    }

    public override bool IncrementToken()
    {
        if (_nextLemma < _lemmas.Length)
        {
            RestoreState(_lemmaState);
            SetTerm(_lemmas[_nextLemma++]);
            _position.PositionIncrement = 0;
            return true;
        }

        ClearLemmas();
        if (!m_input.IncrementToken())
        {
            return false;
        }

        TokenLanguage language = TokenText.GetLanguage(_term.Buffer.AsSpan(0, _term.Length));
        if (_keyword.IsKeyword || language == TokenLanguage.None)
        {
            return true;
        }

        if (_useLemmas && TryEmitLemmas(language))
        {
            return true;
        }

        SnowballProgram snowball = language == TokenLanguage.Russian ? _russianStem : _englishStem;
        snowball.SetCurrent(_term.Buffer, _term.Length);
        snowball.Stem();
        _term.CopyBuffer(snowball.CurrentBuffer, 0, snowball.CurrentBufferLength);
        return true;
    }

    private bool TryEmitLemmas(TokenLanguage language)
    {
        HunspellLemmatizer lemmatizer = language == TokenLanguage.Russian
            ? _russianLemma ??= new HunspellLemmatizer(language)
            : _englishLemma ??= new HunspellLemmatizer(language);
        string? first = lemmatizer.GetLemmas(_term, out _lemmas);
        if (first is null)
        {
            return false;
        }

        if (_lemmas.Length > 0)
        {
            _lemmaState = CaptureState();
        }

        SetTerm(first);
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _russianLemma?.Dispose();
            _englishLemma?.Dispose();
            _russianLemma = null;
            _englishLemma = null;
        }

        base.Dispose(disposing);
    }

    private void SetTerm(string term) => _term.SetEmpty().Append(term);

    private void ClearLemmas()
    {
        _lemmaState = null;
        _lemmas = [];
        _nextLemma = 0;
    }
}
