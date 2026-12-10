using Lucene.Net.Analysis;
using Lucene.Net.Analysis.TokenAttributes;
using Lucene.Net.Analysis.Util;
using Lucene.Net.Util;

namespace SmartFileSearch.Search.Analysis;

internal sealed class SearchNgramFilter(TokenStream input) : TokenFilter(input)
{
    private const int MinimumTermLength = 6;
    private const int MinimumGramLength = 3;
    private const int MaximumGramLength = 5;

    private readonly char[] _source = new char[TokenText.MaxTokenLength];
    private readonly int[] _runeOffsets = new int[TokenText.MaxTokenLength + 1];
    private readonly CharArraySet _seen = new(LuceneVersion.LUCENE_48, 32, ignoreCase: false);
    private readonly ICharTermAttribute _term = input.AddAttribute<ICharTermAttribute>();
    private readonly IPositionIncrementAttribute _position = input.AddAttribute<IPositionIncrementAttribute>();
    private readonly IOffsetAttribute _offset = input.AddAttribute<IOffsetAttribute>();
    private readonly IKeywordAttribute _keyword = input.AddAttribute<IKeywordAttribute>();
    private readonly ITypeAttribute _type = input.AddAttribute<ITypeAttribute>();
    private int _runeCount;
    private int _nextRune;
    private int _gramLength;
    private int _pendingIncrement;
    private int _startOffset;
    private int _endOffset;
    private bool _isKeyword;
    private string _tokenType = "";

    public override void Reset()
    {
        base.Reset();
        _runeCount = 0;
        _nextRune = 0;
        _pendingIncrement = 0;
        _seen.Clear();
    }

    public override bool IncrementToken()
    {
        while (_nextRune + MinimumGramLength <= _runeCount || TryReadTerm())
        {
            int start = _runeOffsets[_nextRune];
            int length = _runeOffsets[_nextRune + _gramLength] - start;
            _gramLength++;
            if (_gramLength > MaximumGramLength || _nextRune + _gramLength > _runeCount)
            {
                _nextRune++;
                _gramLength = MinimumGramLength;
            }

            if (_isKeyword && !_seen.Add(_source, start, length))
            {
                continue;
            }

            ClearAttributes();
            _term.CopyBuffer(_source, start, length);
            _position.PositionIncrement = _pendingIncrement;
            _pendingIncrement = 0;
            _offset.SetOffset(_startOffset, _endOffset);
            _keyword.IsKeyword = _isKeyword;
            _type.Type = _tokenType;
            return true;
        }

        return false;
    }

    public override void End()
    {
        base.End();
        _position.PositionIncrement += _pendingIncrement;
    }

    private bool TryReadTerm()
    {
        while (m_input.IncrementToken())
        {
            int increment = _position.PositionIncrement;
            _pendingIncrement += increment;
            if (increment > 0 && _seen.Count > 0)
            {
                _seen.Clear();
            }

            if (_term.Length < MinimumTermLength)
            {
                continue;
            }

            ReadOnlySpan<char> text = _term.Buffer.AsSpan(0, _term.Length);
            int count = 0;
            int offset = 0;
            foreach (var rune in text.EnumerateRunes())
            {
                _runeOffsets[count++] = offset;
                offset += rune.Utf16SequenceLength;
            }

            if (count < MinimumTermLength)
            {
                continue;
            }

            _runeOffsets[count] = offset;
            _runeCount = count;
            _nextRune = 0;
            _gramLength = MinimumGramLength;
            text.CopyTo(_source);
            _startOffset = _offset.StartOffset;
            _endOffset = _offset.EndOffset;
            _isKeyword = _keyword.IsKeyword;
            _tokenType = _type.Type;
            return true;
        }

        return false;
    }
}
