namespace SmartFileSearch.Core.Text;

/// <summary>Identifies sentence ranges in Russian and English text without changing the source.</summary>
public static class SentenceSplitter
{
    private static readonly string[] Abbreviations =
    [
        "т.е", "т.к", "т.д", "т.п", "г", "гг", "стр", "рис", "ст", "п",
        "e.g", "i.e", "etc", "Mr", "Dr", "vs", "Fig", "No"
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

            // A punctuation mark inside a token (e.g. 192.168.0.1) cannot end a sentence.
            if (end < lastContentEnd && !char.IsWhiteSpace(text[end]))
            {
                index = end - 1;
                continue;
            }

            var next = SkipWhitespace(text, end);
            var singlePeriod = text[index] == '.' && punctuationEnd == index + 1;
            var punctuation = text.AsSpan(index, punctuationEnd - index);
            var ellipsis = (punctuation.Contains('…') || punctuation.Length >= 3) &&
                punctuation.IndexOfAny('!', '?', ';') < 0;
            if (next < lastContentEnd &&
                ((singlePeriod && IsProtectedPeriod(text, index, next)) ||
                 (ellipsis && char.IsLower(text[next]))))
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

    private static bool IsProtectedPeriod(string text, int period, int next)
    {
        var tokenStart = period;
        while (tokenStart > 0 && char.IsLetterOrDigit(text[tokenStart - 1]))
        {
            tokenStart--;
        }

        if (char.IsLetter(text[next]) && period - tokenStart == 1 && char.IsUpper(text[tokenStart]))
        {
            return true;
        }

        if (IsListMarker(text, tokenStart, period, next))
        {
            return true;
        }

        var prefix = text.AsSpan(0, period);
        foreach (var abbreviation in Abbreviations)
        {
            var start = period - abbreviation.Length;
            if (start >= 0 && (start == 0 || !char.IsLetterOrDigit(text[start - 1])) &&
                prefix.EndsWith(abbreviation, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var beforeToken = prefix[..tokenStart].TrimEnd();
        var token = prefix[tokenStart..];
        if (token.Equals("др", StringComparison.OrdinalIgnoreCase) &&
            beforeToken.Length < tokenStart && beforeToken.EndsWith("и", StringComparison.OrdinalIgnoreCase) &&
            (beforeToken.Length == 1 || !char.IsLetterOrDigit(beforeToken[^2])))
        {
            return true;
        }

        // Recognize both compact and spaced forms such as "т.е." and "т. е.".
        return (token.Length == 1 && "екдпЕКДП".Contains(token[0]) &&
                beforeToken.Length < tokenStart && IsRussianAbbreviationPrefix(beforeToken)) ||
               (IsRussianAbbreviationPrefix(text.AsSpan(0, period + 1)) &&
                next + 1 < text.Length && "екдпЕКДП".Contains(text[next]) && text[next + 1] == '.');
    }

    private static bool IsRussianAbbreviationPrefix(ReadOnlySpan<char> text) =>
        text.EndsWith("т.", StringComparison.OrdinalIgnoreCase) &&
        (text.Length == 2 || !char.IsLetterOrDigit(text[^3]));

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

    private static bool IsTerminator(char value) => value is '.' or '!' or '?' or '…' or ';';

    private static bool IsCloser(char value) => value is '"' or '\'' or '»' or '”' or '’' or '›' or ')' or ']' or '}';

}
