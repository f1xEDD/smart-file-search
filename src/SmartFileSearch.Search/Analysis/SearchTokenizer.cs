using System.Globalization;
using System.Text;
using Lucene.Net.Analysis;
using Lucene.Net.Analysis.TokenAttributes;

namespace SmartFileSearch.Search.Analysis;

internal sealed class SearchTokenizer : Tokenizer
{
    private const int MaxIdentifierParts = 32;
    private const int LookaheadSize = 512;
    private const string IdentifierPartType = "identifier-part";

    private readonly ICharTermAttribute _term;
    private readonly IOffsetAttribute _offset;
    private readonly IPositionIncrementAttribute _position;
    private readonly IKeywordAttribute _keyword;
    private readonly ITypeAttribute _type;
    private readonly List<Part> _parts = new(MaxIdentifierParts + 1);
    private readonly HashSet<string> _seenParts = new(StringComparer.Ordinal);
    private readonly StringBuilder _partText = new(TokenText.MaxTokenLength);
    private readonly StringBuilder _wholeText = new(TokenText.MaxTokenLength);
    private readonly InputRune[] _lookahead = new InputRune[LookaheadSize];
    private int _nextPart;
    private int _partIncrement;
    private int _lookaheadStart;
    private int _lookaheadCount;
    private int _readerOffset;
    private int _pendingChar;
    private InputRune? _pendingRune;
    private bool _overflow;
    private bool _email;
    private bool _afterAt;
    private bool _canGroupDigits;

    public SearchTokenizer(TextReader reader) : base(reader)
    {
        _term = AddAttribute<ICharTermAttribute>();
        _offset = AddAttribute<IOffsetAttribute>();
        _position = AddAttribute<IPositionIncrementAttribute>();
        _keyword = AddAttribute<IKeywordAttribute>();
        _type = AddAttribute<ITypeAttribute>();
    }

    internal static TokenKind GetKind(IKeywordAttribute keyword, ITypeAttribute type) =>
        !keyword.IsKeyword ? TokenKind.Word :
        type.Type == IdentifierPartType ? TokenKind.IdentifierPart : TokenKind.IdentifierWhole;

    public override void Reset()
    {
        base.Reset();
        _parts.Clear();
        _seenParts.Clear();
        _nextPart = 0;
        _lookaheadStart = 0;
        _lookaheadCount = 0;
        _readerOffset = 0;
        _pendingChar = -1;
        _pendingRune = null;
        _overflow = false;
    }

    public override bool IncrementToken()
    {
        if (_nextPart < _parts.Count)
        {
            return Emit(_parts[_nextPart++], _partIncrement);
        }

        _parts.Clear();
        _nextPart = 0;
        if (_overflow)
        {
            Part part = ReadPart();
            ContinueOverflow(part);
            return Emit(AsWord(part), 1);
        }

        InputRune next = Peek();
        while (!next.AtEnd && !IsWordCharacter(next.Value))
        {
            Advance();
            next = Peek();
        }

        if (next.AtEnd)
        {
            return false;
        }

        Part first = ReadPart();
        _email = !first.Continues && LooksLikeEmail();
        _afterAt = false;
        _canGroupDigits = first.AllDigits;
        if (first.Continues)
        {
            _overflow = true;
            return Emit(AsWord(first), 1);
        }

        if (!TryConsumeConnector(first, out char connector))
        {
            return EmitSingle(first);
        }

        return EmitChain(first, connector);
    }

    public override void End()
    {
        base.End();
        int end = CorrectOffset(Peek().Start);
        _offset.SetOffset(end, end);
    }

    private bool EmitSingle(Part part)
    {
        if (!part.ContainsNumber && TryExpandContraction(part, out Part expanded))
        {
            _partIncrement = 0;
            _parts.Add(expanded with { Term = "not" });
            return Emit(expanded, 1);
        }

        return part.ContainsNumber
            ? Emit(part with { Kind = TokenKind.IdentifierWhole }, 1)
            : Emit(AsWord(part), 1);
    }

    private bool EmitChain(Part first, char connector)
    {
        _wholeText.Clear().Append(first.Term);
        _parts.Add(first);
        bool identifier = _email || first.ContainsNumber;
        bool allCaps = first.AllCaps;
        Part last;
        do
        {
            last = ReadPart();
            _parts.Add(last);
            if (last.Continues || _parts.Count > MaxIdentifierParts ||
                _wholeText.Length + 1 + last.Term.Length > TokenText.MaxTokenLength)
            {
                ContinueOverflow(last);
                return EmitPartsAsWords();
            }

            _wholeText.Append(connector).Append(last.Term);
            identifier |= connector != '-' || last.ContainsNumber;
            allCaps &= last.AllCaps;
        }
        while (TryConsumeConnector(last, out connector));

        string whole = _wholeText.ToString();
        if (identifier || allCaps)
        {
            DeduplicateIdentifierParts();
            _partIncrement = 0;
            return Emit(first with { Term = whole, End = last.End, Kind = TokenKind.IdentifierWhole }, 1);
        }

        whole = TokenText.FoldLookAlikes(whole);
        if (TokenText.GetLanguage(whole) == TokenLanguage.None)
        {
            return EmitPartsAsWords();
        }

        for (int i = 0; i < _parts.Count; i++)
        {
            _parts[i] = AsWord(_parts[i]);
        }

        _partIncrement = 0;
        return Emit(first with { Term = whole, End = last.End }, 1);
    }

    private void ContinueOverflow(Part part) =>
        _overflow = part.Continues || TryConsumeConnector(part, out _);

    private bool EmitPartsAsWords()
    {
        for (int i = 0; i < _parts.Count; i++)
        {
            _parts[i] = AsWord(_parts[i]);
        }

        _partIncrement = 1;
        return Emit(_parts[_nextPart++], 1);
    }

    private void DeduplicateIdentifierParts()
    {
        _seenParts.Clear();
        int next = 0;
        for (int i = 0; i < _parts.Count; i++)
        {
            Part part = _parts[i];
            if (_seenParts.Add(part.Term))
            {
                _parts[next++] = part with { Kind = TokenKind.IdentifierPart };
            }
        }

        _parts.RemoveRange(next, _parts.Count - next);
    }

    private static Part AsWord(Part part) =>
        part.ContainsNumber ? part : part with { Term = TokenText.FoldLookAlikes(part.Term) };

    private bool Emit(Part part, int increment)
    {
        ClearAttributes();
        _term.SetEmpty().Append(part.Term);
        _offset.SetOffset(CorrectOffset(part.Start), CorrectOffset(part.End));
        _position.PositionIncrement = increment;
        _keyword.IsKeyword = part.Kind != TokenKind.Word;
        if (part.Kind == TokenKind.IdentifierPart)
        {
            _type.Type = IdentifierPartType;
        }

        return true;
    }

    private Part ReadPart()
    {
        int start = Peek().Start;
        int end = start;
        int compatibilityLength = 0;
        bool containsNumber = false;
        bool allDigits = true;
        bool endsWithDigit = false;
        bool allCaps = true;
        bool continues = false;
        _partText.Clear();
        Span<char> utf16 = stackalloc char[2];

        InputRune current;
        while (!(current = Peek()).AtEnd)
        {
            Rune rune = current.Value;
            if (TokenText.IsIgnored(rune))
            {
                Advance();
                continue;
            }

            bool isWord = IsWordCharacter(rune);
            if (!isWord && !TokenText.IsMark(Rune.GetUnicodeCategory(rune)))
            {
                break;
            }

            int width = rune.EncodeToUtf16(utf16);
            string? folded = GetCompatibilityForm(rune);
            int foldedWidth = folded?.Length ?? width;
            if (_partText.Length + width > TokenText.MaxTokenLength ||
                compatibilityLength + foldedWidth > TokenText.MaxTokenLength)
            {
                continues = true;
                break;
            }

            _partText.Append(utf16[..width]);
            compatibilityLength += foldedWidth;
            if (isWord)
            {
                Rune letterOrDigit = folded is null ? rune : Rune.GetRuneAt(folded, 0);
                endsWithDigit = Rune.IsDigit(letterOrDigit) && letterOrDigit.Utf16SequenceLength == foldedWidth;
                containsNumber |= endsWithDigit || Rune.IsNumber(rune) ||
                    (folded is not null && Rune.IsNumber(letterOrDigit));
                allDigits &= endsWithDigit;
                allCaps = allCaps && Rune.IsUpper(letterOrDigit);
            }
            else
            {
                allDigits = false;
            }

            end = current.End;
            Advance();
        }

        return new Part(TokenText.Normalize(_partText.ToString()), start, end,
            containsNumber, allDigits, endsWithDigit, allCaps, continues);
    }

    private bool TryExpandContraction(Part part, out Part expanded)
    {
        expanded = part;
        if (Peek().Value.Value is not ('\'' or 0x2019) ||
            !part.Term.EndsWith('n') || part.Term.Length < 2 ||
            Peek(1).Value.Value is not ('t' or 'T') ||
            IsWordCharacter(Peek(2).Value) || TokenText.IsMark(Rune.GetUnicodeCategory(Peek(2).Value)) ||
            TokenText.GetLanguage(part.Term) != TokenLanguage.English)
        {
            return false;
        }

        int end = Peek(1).End;
        Advance();
        Advance();
        string term = part.Term switch
        {
            "can" => "can",
            "won" => "will",
            "shan" => "shall",
            _ => part.Term[..^1]
        };
        expanded = part with { Term = term, End = end };
        return true;
    }

    private bool LooksLikeEmail()
    {
        if (EmailConnector(Peek().Value) == '\0')
        {
            return false;
        }

        bool afterAt = false;
        bool afterDomainDot = false;
        bool needsWord = false;
        for (int i = 0; i <= TokenText.MaxTokenLength; i++)
        {
            InputRune next = Peek(i);
            if (next.AtEnd)
            {
                return false;
            }

            Rune rune = next.Value;
            if (TokenText.IsIgnored(rune))
            {
                continue;
            }

            if (IsWordCharacter(rune))
            {
                if (afterDomainDot)
                {
                    return true;
                }

                needsWord = false;
                continue;
            }

            if (needsWord)
            {
                return false;
            }

            char connector = EmailConnector(rune);
            if (connector == '\0')
            {
                if (TokenText.IsMark(Rune.GetUnicodeCategory(rune)))
                {
                    continue;
                }

                return false;
            }

            if (connector == '@')
            {
                if (afterAt)
                {
                    return false;
                }

                afterAt = true;
            }

            afterDomainDot = afterAt && connector == '.';
            needsWord = true;
        }

        return false;
    }

    private bool TryConsumeConnector(Part left, out char connector)
    {
        Rune rune = Peek().Value;
        connector = _email ? EmailConnector(rune) : NormalConnector(left, rune);
        if (connector == '\0' || (connector == '@' && _afterAt))
        {
            return false;
        }

        int nextIndex = TokenText.IsIgnored(Peek(1).Value) ? 2 : 1;
        Rune next = Peek(nextIndex).Value;
        bool joins = connector switch
        {
            ' ' => HasThreeDigitGroup(nextIndex),
            '.' or '/' or ',' or ':' when !_email => IsDigit(next),
            _ => IsWordCharacter(next)
        };
        if (!joins)
        {
            return false;
        }

        _afterAt |= connector == '@';
        _canGroupDigits &= connector == ' ';
        for (int i = 0; i < nextIndex; i++)
        {
            Advance();
        }

        return true;
    }

    private bool HasThreeDigitGroup(int index)
    {
        for (int digit = 0; digit < 3; digit++)
        {
            if (!IsDigit(Peek(index++).Value))
            {
                return false;
            }

            if (TokenText.IsIgnored(Peek(index).Value))
            {
                index++;
            }
        }

        Rune next = Peek(index).Value;
        return !IsWordCharacter(next) && !TokenText.IsMark(Rune.GetUnicodeCategory(next));
    }

    private char NormalConnector(Part left, Rune rune)
    {
        if (TokenText.IsHyphen(rune))
        {
            return '-';
        }

        return rune.Value switch
        {
            '_' or 0xFF3F => '_',
            ' ' or 0x00A0 or 0x202F when _canGroupDigits && left.AllDigits => ' ',
            '.' or 0xFF0E when left.EndsWithDigit => '.',
            '/' or 0xFF0F when left.EndsWithDigit => '/',
            ',' or 0xFF0C when left.EndsWithDigit => ',',
            ':' or 0xFF1A when left.EndsWithDigit => ':',
            _ => '\0'
        };
    }

    private static char EmailConnector(Rune rune) => rune.Value switch
    {
        '_' or 0xFF3F => '_',
        '.' or 0xFF0E => '.',
        '@' or 0xFF20 => '@',
        _ => TokenText.IsHyphen(rune) ? '-' : '\0'
    };

    private static bool IsDigit(Rune rune)
    {
        if (Rune.IsDigit(rune))
        {
            return true;
        }

        string? folded = GetCompatibilityForm(rune);
        return folded is { Length: 1 } && char.IsAsciiDigit(folded[0]);
    }

    private static bool IsWordCharacter(Rune rune)
    {
        if (rune.IsAscii)
        {
            return char.IsAsciiLetterOrDigit((char)rune.Value);
        }

        if (Rune.IsLetter(rune) || Rune.IsNumber(rune))
        {
            return true;
        }

        if (rune.Value is 0x2116 or 0x2122 or 0x2120 or 0x2121 ||
            Rune.GetUnicodeCategory(rune) != UnicodeCategory.OtherSymbol)
        {
            return false;
        }

        string folded = rune.ToString().Normalize(NormalizationForm.FormKC);
        Rune value = Rune.GetRuneAt(folded, 0);
        return value.Utf16SequenceLength == folded.Length && Rune.IsLetterOrDigit(value);
    }

    private static string? GetCompatibilityForm(Rune rune) =>
        rune.Value is <= 0x7F or >= 0x0400 and <= 0x045F ? null :
            rune.ToString().Normalize(NormalizationForm.FormKC);

    private InputRune Peek(int index = 0)
    {
        while (index >= _lookaheadCount)
        {
            if (_lookaheadCount > 0)
            {
                InputRune last = _lookahead[(_lookaheadStart + _lookaheadCount - 1) % LookaheadSize];
                if (last.AtEnd)
                {
                    return last;
                }
            }

            _lookahead[(_lookaheadStart + _lookaheadCount++) % LookaheadSize] = ReadInput();
        }

        return _lookahead[(_lookaheadStart + index) % LookaheadSize];
    }

    private void Advance()
    {
        _lookaheadStart = (_lookaheadStart + 1) % LookaheadSize;
        _lookaheadCount--;
    }

    private InputRune ReadInput()
    {
        InputRune first = _pendingRune ?? ReadRune();
        _pendingRune = null;
        if (!TokenText.IsIgnored(first.Value))
        {
            return first;
        }

        // One lookahead entry per ignored run keeps lookahead bounded even across long runs.
        InputRune next;
        do
        {
            next = ReadRune();
        }
        while (TokenText.IsIgnored(next.Value));

        _pendingRune = next;
        return first with { End = next.Start };
    }

    private InputRune ReadRune()
    {
        int first = _pendingChar >= 0 ? _pendingChar : m_input.Read();
        _pendingChar = -1;
        int start = _readerOffset;
        if (first < 0)
        {
            return new InputRune(default, start, start);
        }

        char ch = (char)first;
        _readerOffset++;
        if (char.IsHighSurrogate(ch))
        {
            _pendingChar = m_input.Read();
            if (_pendingChar >= 0 && Rune.TryCreate(ch, (char)_pendingChar, out Rune pair))
            {
                _pendingChar = -1;
                return new InputRune(pair, start, ++_readerOffset);
            }
        }

        Rune value = Rune.TryCreate(ch, out Rune single) ? single : Rune.ReplacementChar;
        return new InputRune(value, start, _readerOffset);
    }

    private readonly record struct InputRune(Rune Value, int Start, int End)
    {
        public bool AtEnd => Start == End;
    }

    private readonly record struct Part(
        string Term, int Start, int End, bool ContainsNumber, bool AllDigits,
        bool EndsWithDigit, bool AllCaps, bool Continues, TokenKind Kind = TokenKind.Word);
}
