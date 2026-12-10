using System.Buffers;
using System.Globalization;
using System.Text;

namespace SmartFileSearch.Search.Analysis;

internal static class TokenText
{
    public const int MaxTokenLength = 255;
    private const string LatinLookAlikes = "aeopcxykmthb";
    private const string CyrillicLookAlikes = "аеорсхукмтнв";
    private static readonly SearchValues<char> LookAlikes = SearchValues.Create(LatinLookAlikes);

    public static string Normalize(string text)
    {
        if (text.Contains('\u0300') || text.Contains('\u0301'))
        {
            text = StripCyrillicStress(text);
        }

        return text.Normalize(NormalizationForm.FormKC).ToLowerInvariant().Replace('ё', 'е');
    }

    public static string FoldLookAlikes(string term)
    {
        if (!term.AsSpan().ContainsAny(LookAlikes) || !term.AsSpan().ContainsAnyExceptInRange('\0', '\u007F'))
        {
            return term;
        }

        int cyrillicCount = 0;
        int otherLetters = 0;
        foreach (Rune rune in term.EnumerateRunes())
        {
            if (GetScript(rune) == TokenLanguage.Russian)
            {
                cyrillicCount++;
            }
            else if (Rune.IsLetter(rune))
            {
                otherLetters++;
            }
        }

        if (cyrillicCount <= otherLetters)
        {
            return term;
        }

        return string.Create(term.Length, term, static (destination, source) =>
        {
            for (int i = 0; i < source.Length; i++)
            {
                int index = LatinLookAlikes.IndexOf(source[i]);
                destination[i] = index < 0 ? source[i] : CyrillicLookAlikes[index];
            }
        });
    }

    private static string StripCyrillicStress(string text)
    {
        var script = TokenLanguage.None;
        Span<char> result = text.Length <= MaxTokenLength ? stackalloc char[text.Length] : new char[text.Length];
        int length = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if ((rune.Value is 0x0300 or 0x0301) && script == TokenLanguage.Russian)
            {
                continue;
            }

            if (!IsMark(Rune.GetUnicodeCategory(rune)))
            {
                script = GetScript(rune);
            }

            length += rune.EncodeToUtf16(result[length..]);
        }

        return length == text.Length ? text : new string(result[..length]);
    }

    public static bool IsMark(UnicodeCategory category) =>
        category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or
            UnicodeCategory.EnclosingMark;

    public static TokenLanguage GetLanguage(ReadOnlySpan<char> term)
    {
        var language = TokenLanguage.None;
        foreach (Rune rune in term.EnumerateRunes())
        {
            if (IsMark(Rune.GetUnicodeCategory(rune)) || IsHyphen(rune))
            {
                continue;
            }

            TokenLanguage script = GetScript(rune);
            if (script is TokenLanguage.None || (language is not TokenLanguage.None && language != script))
            {
                return TokenLanguage.None;
            }

            language = script;
        }

        return language;
    }

    public static bool IsHyphen(Rune rune) => rune.Value is '-' or 0x2010 or 0x2011 or 0xFE63 or 0xFF0D;

    public static bool IsIgnored(Rune rune) =>
        rune.Value is 0x00AD or 0x200B or 0x200C or 0x200D or 0x2060 or 0xFEFF;

    private static TokenLanguage GetScript(Rune rune)
    {
        if (!Rune.IsLetter(rune))
        {
            return TokenLanguage.None;
        }

        // Unicode letter ranges for the Cyrillic and Latin scripts after compatibility folding.
        return rune.Value switch
        {
            >= 0x0400 and <= 0x052F or >= 0x1C80 and <= 0x1C8A or 0x1D2B or 0x1D78 or
            >= 0xA640 and <= 0xA69D or >= 0x1E030 and <= 0x1E06D =>
                TokenLanguage.Russian,
            >= 'a' and <= 'z' or >= 'A' and <= 'Z' or
            >= 0x00C0 and <= 0x02B8 or >= 0x02E0 and <= 0x02E4 or
            >= 0x1D00 and <= 0x1D25 or >= 0x1D2C and <= 0x1D5C or >= 0x1D62 and <= 0x1D65 or
            >= 0x1D6B and <= 0x1D77 or >= 0x1D79 and <= 0x1DBE or >= 0x1E00 and <= 0x1EFF or
            0x2132 or 0x214E or 0x2183 or 0x2184 or
            >= 0x2C60 and <= 0x2C7F or >= 0xA722 and <= 0xA787 or >= 0xA78B and <= 0xA7FF or
            >= 0xAB30 and <= 0xAB69 or
            >= 0x10780 and <= 0x107BF or >= 0x1DF00 and <= 0x1DFFF =>
                TokenLanguage.English,
            _ => TokenLanguage.None
        };
    }
}
