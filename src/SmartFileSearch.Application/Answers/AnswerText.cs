using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartFileSearch.Application.Answers;

internal static partial class AnswerText
{
    private static readonly string[] ControlTags =
    [
        "<tool_call>", "</tool_call>", "<tool_response>", "</tool_response>",
        "<tts_pad>", "<tts_text_bos>", "<tts_text_eod>", "<tts_text_bos_single>"
    ];

    public static bool HasNoAnswerMarker(string text) => NoAnswerMarker().IsMatch(text);

    public static string LimitWords(string text, int limit)
    {
        int words = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsWhiteSpace(text[i]) && (i == 0 || char.IsWhiteSpace(text[i - 1])) && ++words > limit)
            {
                return text[..i].TrimEnd();
            }
        }

        return text;
    }

    public static string WithoutThinking(string text)
    {
        const string open = "<think>";
        const string close = "</think>";
        var visible = new StringBuilder(text.Length);
        int start = 0;
        int depth = 0;
        while (start < text.Length)
        {
            int marker = text.IndexOf('<', start);
            int end = marker < 0 ? text.Length : marker;
            if (depth == 0)
            {
                visible.Append(text, start, end - start);
            }

            if (marker < 0)
            {
                break;
            }

            var remainder = text.AsSpan(marker);
            if (remainder.StartsWith(open, StringComparison.OrdinalIgnoreCase))
            {
                depth++;
                start = marker + open.Length;
                continue;
            }

            if (remainder.StartsWith(close, StringComparison.OrdinalIgnoreCase))
            {
                depth = Math.Max(0, depth - 1);
                start = marker + close.Length;
                continue;
            }

            if (remainder.StartsWith("<|", StringComparison.Ordinal))
            {
                int tokenEnd = remainder.IndexOf("|>", StringComparison.Ordinal);
                if (tokenEnd < 0)
                {
                    break;
                }

                start = marker + tokenEnd + 2;
                continue;
            }

            int skip = 0;
            foreach (string tag in ControlTags)
            {
                if (remainder.StartsWith(tag, StringComparison.OrdinalIgnoreCase))
                {
                    skip = tag.Length;
                    break;
                }

                if (tag.AsSpan().StartsWith(remainder, StringComparison.OrdinalIgnoreCase))
                {
                    return visible.ToString();
                }
            }

            if (skip > 0)
            {
                start = marker + skip;
                continue;
            }

            if (open.AsSpan().StartsWith(remainder, StringComparison.OrdinalIgnoreCase) ||
                close.AsSpan().StartsWith(remainder, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (depth == 0)
            {
                visible.Append('<');
            }

            start = marker + 1;
        }

        return visible.ToString();
    }

    public static string Streaming(string text, ImmutableArray<AnswerCitation> sources)
    {
        string trimmed = text.TrimStart();
        Match incomplete = IncompleteCitation().Match(trimmed);
        if (incomplete.Success)
        {
            trimmed = trimmed[..incomplete.Index];
        }

        int start = trimmed.Length;
        while (start > 0 && (char.IsLetterOrDigit(trimmed[start - 1]) || trimmed[start - 1] == '_'))
        {
            start--;
        }

        if (AnswerPromptBuilder.NoAnswer.AsSpan().StartsWith(trimmed.AsSpan(start), StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..start];
        }
        var validated = Validate(trimmed, sources);
        return validated.Citations.IsEmpty && HasNoAnswerMarker(text) ? string.Empty : validated.Text;
    }

    public static (string Text, ImmutableArray<AnswerCitation> Citations, int Invalid) Validate(
        string text, ImmutableArray<AnswerCitation> sources)
    {
        var citations = ImmutableArray.CreateBuilder<AnswerCitation>();
        int invalid = 0;
        string cleaned = CitationPattern().Replace(text, match =>
        {
            var labels = new StringBuilder();
            foreach (Match part in CitationPart().Matches(match.Groups[1].Value))
            {
                var first = part.Groups[1];
                var last = part.Groups[2];
                if (!long.TryParse(first.ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long start) ||
                    (last.Success && !long.TryParse(last.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out _)) ||
                    first.ValueSpan.StartsWith("+", StringComparison.Ordinal))
                {
                    AddInvalid(1);
                    continue;
                }

                long end = last.Success ? long.Parse(last.ValueSpan, CultureInfo.InvariantCulture) : start;
                if (end < start)
                {
                    (start, end) = (end, start);
                }

                int firstValid = (int)Math.Clamp(start, 1, (long)sources.Length + 1);
                int lastValid = (int)Math.Clamp(end, 0, sources.Length);
                // Only visit real sources, even when a model emits an enormous range.
                AddInvalid((decimal)end - start + 1 - Math.Max(0, lastValid - firstValid + 1));
                for (int number = firstValid; number <= lastValid; number++)
                {
                    var citation = sources[number - 1];
                    if (!citations.Contains(citation))
                    {
                        citations.Add(citation);
                    }
                    labels.Append('[').Append(number.ToString(CultureInfo.InvariantCulture)).Append(']');
                }
            }

            return labels.ToString();
        });

        return (NoAnswerMarker().Replace(cleaned, string.Empty), citations.ToImmutable(), invalid);

        void AddInvalid(decimal count) => invalid = (int)Math.Min(int.MaxValue, invalid + count);
    }

    [GeneratedRegex(@"\[\s*([+-]?[0-9]+(?:\s*[-–]\s*[0-9]+)?(?:\s*,\s*[+-]?[0-9]+(?:\s*[-–]\s*[0-9]+)?)*)\s*\]", RegexOptions.CultureInvariant)]
    private static partial Regex CitationPattern();

    [GeneratedRegex(@"([+-]?[0-9]+)(?:\s*[-–]\s*([0-9]+))?", RegexOptions.CultureInvariant)]
    private static partial Regex CitationPart();

    [GeneratedRegex(@"\[[0-9+\s,–-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex IncompleteCitation();

    [GeneratedRegex(@"\bNO_ANSWER\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoAnswerMarker();
}
