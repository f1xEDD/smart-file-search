using System.Globalization;
using System.Text;
using Lucene.Net.Analysis;
using Lucene.Net.Analysis.TokenAttributes;

namespace SmartFileSearch.Search.Analysis;

internal sealed class SearchTokenizer : Tokenizer
{
    private readonly ICharTermAttribute _term;
    private readonly IOffsetAttribute _offset;
    private readonly IPositionIncrementAttribute _position;
    private readonly IKeywordAttribute _keyword;
    private readonly List<Part> _parts = [];
    private readonly StringBuilder _buffer = new();
    private int _nextPart;
    private int _offsetInReader;
    private Rune _current;
    private int _currentWidth;
    private int _pendingChar;
    private bool _atEnd;

    public SearchTokenizer(TextReader reader) : base(reader)
    {
        _term = AddAttribute<ICharTermAttribute>();
        _offset = AddAttribute<IOffsetAttribute>();
        _position = AddAttribute<IPositionIncrementAttribute>();
        _keyword = AddAttribute<IKeywordAttribute>();
    }

    public override void Reset()
    {
        base.Reset();
        _parts.Clear();
        _nextPart = 0;
        _offsetInReader = 0;
        _currentWidth = 0;
        _pendingChar = -1;
        Advance();
    }

    public override bool IncrementToken()
    {
        if (_nextPart < _parts.Count)
        {
            return Emit(_parts[_nextPart++], 0);
        }

        while (!_atEnd && !IsWordCharacter(_current))
        {
            Advance();
        }

        if (_atEnd)
        {
            return false;
        }

        Part first = ReadPart(out bool endsWithNumber);
        _parts.Clear();
        _nextPart = 0;
        StringBuilder? identifier = null;
        int end = first.End;
        while (TryReadConnector(endsWithNumber, out Rune connector))
        {
            if (identifier is null)
            {
                identifier = new StringBuilder(first.Term);
                _parts.Add(first);
            }

            Part next = ReadPart(out endsWithNumber);
            identifier.Append(connector.ToString()).Append(next.Term);
            _parts.Add(next);
            end = next.End;
        }

        return identifier is null
            ? Emit(first, 1)
            : Emit(new Part(TokenText.Normalize(identifier.ToString()), first.Start, end), 1, isIdentifier: true);
    }

    public override void End()
    {
        base.End();
        int end = CorrectOffset(_offsetInReader);
        _offset.SetOffset(end, end);
    }

    private bool Emit(Part part, int increment, bool isIdentifier = false)
    {
        ClearAttributes();
        _term.SetEmpty().Append(part.Term);
        _offset.SetOffset(CorrectOffset(part.Start), CorrectOffset(part.End));
        _position.PositionIncrement = increment;
        _keyword.IsKeyword = isIdentifier;
        return true;
    }

    private Part ReadPart(out bool endsWithNumber)
    {
        int start = _offsetInReader;
        int end = start;
        endsWithNumber = false;
        _buffer.Clear();
        Span<char> utf16 = stackalloc char[2];

        while (!_atEnd)
        {
            if (_current.Value == 0x00AD)
            {
                Advance();
                continue;
            }

            if (IsWordCharacter(_current))
            {
                endsWithNumber = Rune.IsNumber(_current);
            }
            else if (!TokenText.IsMark(Rune.GetUnicodeCategory(_current)))
            {
                break;
            }

            int width = _current.EncodeToUtf16(utf16);
            _buffer.Append(utf16[..width]);
            Advance();
            end = _offsetInReader;
        }

        return new Part(TokenText.Normalize(_buffer.ToString()), start, end);
    }

    private bool TryReadConnector(bool endsWithNumber, out Rune connector)
    {
        connector = _current;
        bool hyphen = TokenText.IsHyphen(connector);
        bool numericSeparator = endsWithNumber && connector.Value is '.' or '/' or 0xFF0E or 0xFF0F;
        if (!hyphen && !numericSeparator)
        {
            return false;
        }

        Advance();
        while (!_atEnd && _current.Value == 0x00AD)
        {
            Advance();
        }

        return !_atEnd && (hyphen ? IsWordCharacter(_current) : Rune.IsNumber(_current));
    }

    private void Advance()
    {
        _offsetInReader += _currentWidth;
        int first = _pendingChar >= 0 ? _pendingChar : m_input.Read();
        _pendingChar = -1;
        _atEnd = first < 0;
        _current = default;
        _currentWidth = 0;
        if (_atEnd)
        {
            return;
        }

        char ch = (char)first;
        _currentWidth = 1;
        if (char.IsHighSurrogate(ch))
        {
            _pendingChar = m_input.Read();
            if (_pendingChar >= 0 && Rune.TryCreate(ch, (char)_pendingChar, out _current))
            {
                _currentWidth = 2;
                _pendingChar = -1;
                return;
            }
        }

        if (!Rune.TryCreate(ch, out _current))
        {
            _current = Rune.ReplacementChar;
        }
    }

    private static bool IsWordCharacter(Rune rune)
    {
        if (Rune.IsLetter(rune) || Rune.IsNumber(rune))
        {
            return true;
        }

        if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.OtherSymbol)
        {
            return false;
        }

        // Compatibility symbols such as Ⓐ and ㎏ can form words after folding.
        foreach (Rune folded in rune.ToString().Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (!Rune.IsLetter(folded) && !Rune.IsNumber(folded) &&
                !TokenText.IsMark(Rune.GetUnicodeCategory(folded)))
            {
                return false;
            }
        }

        return true;
    }

    private readonly record struct Part(string Term, int Start, int End);
}
