namespace SmartFileSearch.Core.Text;

/// <summary>Identifies sentence ranges in Russian and English text without changing the source.</summary>
public static class SentenceSplitter
{
    private static readonly string[] Abbreviations =
    [
        "т.е", "т.к", "т.н", "н.э", "стр", "рис", "ст", "п",
        "см", "ср", "напр", "им", "ул", "д", "руб", "коп", "тыс", "млн", "млрд", "ч", "мин", "вв",
        "e.g", "i.e", "Mr", "Dr", "vs", "Fig", "No", "Prof", "Mrs", "Ms", "Jr", "Sr", "St",
        "Inc", "Ltd", "Co", "al", "approx", "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul",
        "Aug", "Sep", "Sept", "Oct", "Nov", "Dec"
    ];

    /// <summary>Returns half-open UTF-16 ranges, omitting whitespace at sentence boundaries.</summary>
    public static IEnumerable<Range> Split(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return SplitCore(text);
    }

    private static IEnumerable<Range> SplitCore(string text)
    {
        var start = SkipWhitespace(text, 0);
        var lastContentEnd = text.AsSpan().TrimEnd().Length;
        for (var index = start; index < lastContentEnd; index++)
        {
            if (!IsTerminator(text[index]))
            {
                continue;
            }

            var punctuationEnd = index + 1;
            while (punctuationEnd < lastContentEnd && IsTerminator(text[punctuationEnd]))
            {
                punctuationEnd++;
            }

            var end = punctuationEnd;
            while (end < lastContentEnd && IsCloser(text[end]))
            {
                end++;
            }

            // Punctuation inside a token (e.g. 192.168.0.1) cannot end a sentence.
            if (end < lastContentEnd && !char.IsWhiteSpace(text[end]))
            {
                index = end - 1;
                continue;
            }

            var next = SkipWhitespace(text, end);
            if (next < lastContentEnd && ContinuesSentence(text, index, punctuationEnd, next))
            {
                index = end - 1;
                continue;
            }

            yield return start..end;
            start = next;
            index = start - 1;
        }

        if (start < lastContentEnd)
        {
            yield return start..lastContentEnd;
        }
    }

    private static bool ContinuesSentence(string text, int start, int end, int next)
    {
        var punctuation = text.AsSpan(start, end - start);
        if (punctuation is ".")
        {
            return IsProtectedPeriod(text, start, next);
        }

        var ellipsis = (punctuation.Contains('…') || punctuation.Length >= 3) &&
            punctuation.IndexOfAny('!', '?') < 0;
        if (ellipsis && (char.IsLower(text[next]) ||
            (punctuation.Length >= 4 && char.IsDigit(text[next]) && punctuation.IndexOfAnyExcept('.') < 0)))
        {
            return true;
        }

        // In Russian direct speech the lowercase attribution belongs to the same sentence.
        if (text[next] != '—' || (!ellipsis && punctuation.IndexOfAny('!', '?') < 0))
        {
            return false;
        }

        var attribution = SkipWhitespace(text, next + 1);
        return attribution < text.Length && char.IsLower(text[attribution]);
    }

    private static bool IsProtectedPeriod(string text, int period, int next)
    {
        var tokenStart = period;
        while (tokenStart > 0 && char.IsLetterOrDigit(text[tokenStart - 1]))
        {
            tokenStart--;
        }

        var prefix = text.AsSpan(0, period);
        var token = prefix[tokenStart..];
        var beforeToken = prefix[..tokenStart].TrimEnd();
        var afterWhitespace = beforeToken.Length != tokenStart;
        var startsSentence = char.IsUpper(text[next]);

        if (token.Equals("г", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("гг", StringComparison.OrdinalIgnoreCase))
        {
            return !startsSentence || beforeToken.IsEmpty || !char.IsDigit(beforeToken[^1]);
        }

        if (EndsWithToken(prefix, "т.д") || EndsWithToken(prefix, "т.п") || EndsWithToken(prefix, "etc") ||
            (token.Equals("др", StringComparison.OrdinalIgnoreCase) && afterWhitespace && EndsWithToken(beforeToken, "и")))
        {
            return !startsSentence;
        }

        if (afterWhitespace && EndsWithToken(beforeToken, "т."))
        {
            if (token.Length == 1 && "дпДП".Contains(token[0]))
            {
                return !startsSentence;
            }

            if (token.Length == 1 && "екнЕКН".Contains(token[0]))
            {
                return true;
            }
        }

        if ((EndsWithToken(text.AsSpan(0, period + 1), "т.") &&
                next + 1 < text.Length && "екдпнЕКДПН".Contains(text[next]) && text[next + 1] == '.') ||
            IsListMarker(text, tokenStart, period, next))
        {
            return true;
        }

        foreach (var abbreviation in Abbreviations)
        {
            if (EndsWithToken(prefix, abbreviation))
            {
                return true;
            }
        }

        // Preserve chains of spaced initials before a surname (A. S. Pushkin).
        // A single capital before a capitalized word is ambiguous and ends the sentence (Plan B. Then).
        return token.Length == 1 && char.IsUpper(token[0]) &&
            (char.IsLower(text[next]) ||
             (startsSentence && (IsInitialAt(text, next) ||
                (afterWhitespace && beforeToken.Length >= 2 && IsInitialAt(text, beforeToken.Length - 2)))));
    }

    private static bool IsInitialAt(string text, int start) =>
        start + 1 < text.Length && char.IsUpper(text[start]) && text[start + 1] == '.' &&
        (start == 0 || char.IsWhiteSpace(text[start - 1])) &&
        (start + 2 == text.Length || char.IsWhiteSpace(text[start + 2]));

    private static bool EndsWithToken(ReadOnlySpan<char> text, string token) =>
        text.EndsWith(token, StringComparison.OrdinalIgnoreCase) &&
        (text.Length == token.Length || !char.IsLetterOrDigit(text[^(token.Length + 1)]));

    private static bool IsListMarker(string text, int start, int period, int next)
    {
        if (start == period || !char.IsAsciiDigit(text[start]))
        {
            return false;
        }

        for (var index = start; index < period; index++)
        {
            if (!char.IsAsciiDigit(text[index]))
            {
                return false;
            }
        }

        for (var index = period + 1; index < next; index++)
        {
            if (text[index] is '\r' or '\n')
            {
                return false;
            }
        }

        while (start > 0 && text[start - 1] is ' ' or '\t')
        {
            start--;
        }

        return start == 0 || text[start - 1] is '\r' or '\n';
    }

    private static int SkipWhitespace(string text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        return index;
    }

    private static bool IsTerminator(char value) => value is '.' or '!' or '?' or '…';

    private static bool IsCloser(char value) => value is '"' or '\'' or '»' or '”' or '’' or '›' or ')' or ']' or '}';
}
