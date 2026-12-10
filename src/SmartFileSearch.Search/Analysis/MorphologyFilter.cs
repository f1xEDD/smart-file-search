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
    private readonly char[] _stemBuffer = new char[TokenText.MaxTokenLength];
    private readonly List<string> _lemmas = new(HunspellLemmatizer.MaxVariants);
    private HunspellLemmatizer? _russianLemma;
    private HunspellLemmatizer? _englishLemma;
    private AttributeSource.State? _lemmaState;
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
        if (_nextLemma < _lemmas.Count)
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

        if (_keyword.IsKeyword)
        {
            return true;
        }

        TokenLanguage language = TokenText.GetLanguage(_term.Buffer.AsSpan(0, _term.Length));
        if (language == TokenLanguage.None)
        {
            return true;
        }

        if (_useLemmas && TryEmitLemmas(language))
        {
            return true;
        }

        SnowballProgram snowball = language == TokenLanguage.Russian ? _russianStem : _englishStem;
        _term.Buffer.AsSpan(0, _term.Length).CopyTo(_stemBuffer);
        snowball.SetCurrent(_stemBuffer, _term.Length);
        snowball.Stem();
        if (snowball.CurrentBufferLength is > 0 and <= TokenText.MaxTokenLength)
        {
            _term.CopyBuffer(snowball.CurrentBuffer, 0, snowball.CurrentBufferLength);
        }
        return true;
    }

    private bool TryEmitLemmas(TokenLanguage language)
    {
        HunspellLemmatizer lemmatizer = language == TokenLanguage.Russian
            ? _russianLemma ??= new HunspellLemmatizer(language)
            : _englishLemma ??= new HunspellLemmatizer(language);
        lemmatizer.GetLemmas(_term, _lemmas);
        if (_lemmas.Count == 0)
        {
            return false;
        }

        if (_lemmas.Count > 1)
        {
            _lemmaState = CaptureState();
        }

        SetTerm(_lemmas[0]);
        _nextLemma = 1;
        return true;
    }

    private void SetTerm(string term) => _term.SetEmpty().Append(term);

    private void ClearLemmas()
    {
        _lemmaState = null;
        _lemmas.Clear();
        _nextLemma = 0;
    }
}
