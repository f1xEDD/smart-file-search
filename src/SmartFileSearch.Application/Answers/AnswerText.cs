using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartFileSearch.Application.Answers;

internal static partial class AnswerText
{
    private const int PhraseLength = 6;
    private static readonly HashSet<string> FullInstructions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> InstructionPhrases = BuildInstructionPhrases();

    private static readonly string[] ControlTags =
    [
        "<tool_call>", "</tool_call>", "<tool_response>", "</tool_response>",
        "<tts_pad>", "<tts_text_bos>", "<tts_text_eod>", "<tts_text_bos_single>"
    ];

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

    public static string WithoutThinking(string text, bool streaming = false)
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
                    if (streaming && !remainder.ContainsAny(' ', '\n', '\r')) break;
                    if (depth == 0) visible.Append("<|");
                    start = marker + 2;
                    continue;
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

    public static (string Text, ImmutableArray<AnswerCitation> Citations, int Invalid, AnswerOutcome Outcome,
        int BeforeFilter) Parse(
        string raw, ImmutableArray<AnswerCitation> sources, int wordLimit, bool streaming)
    {
        string text = WithoutThinking(raw, streaming).TrimStart();
        if (streaming)
        {
            text = HideIncompleteMarker(IncompleteCitation().Replace(text, string.Empty));
        }

        // Only a standalone decision line is metadata. Preserve ordinary English prose.
        text = AnswerLine().Replace(text, string.Empty, 1).TrimStart();
        Match leading = PartialMarker().Match(text);
        bool marked = leading.Success && leading.Index == 0;
        if (marked)
        {
            text = text[leading.Length..].TrimStart();
        }

        Match boundary = SentenceEnd().Match(text);
        if (!boundary.Success && streaming)
        {
            return (string.Empty, [], 0, AnswerOutcome.NoAnswer, 0);
        }
        int end = boundary.Success ? boundary.Index + boundary.Length : text.Length;
        string first = text[..end];
        if (IsInstruction(first) && (Validate(first, sources).Citations.IsEmpty ||
            FullInstructions.Contains(string.Join(' ', Words(first)))))
        {
            text = text[end..].TrimStart();
        }

        marked |= PartialMarker().IsMatch(text);
        text = PartialMarker().Replace(text, string.Empty).TrimStart();
        Match refusal = NoAnswerMarker().Match(text);
        int discardedInvalid = 0;
        if (refusal.Success)
        {
            marked = true;
            // A trailing refusal applies to the preceding explanation only. Never let a later
            // citation support it. Retain compatibility with a leading marker followed by evidence.
            if (refusal.Index > 0)
            {
                discardedInvalid = Validate(text[(refusal.Index + refusal.Length)..], sources).Invalid;
                text = text[..refusal.Index];
            }
            else
            {
                text = NoAnswerMarker().Replace(text, string.Empty).TrimStart();
            }
        }

        text = LimitWords(text, wordLimit);
        var validated = Validate(text, sources);
        int invalid = (int)Math.Min(int.MaxValue, (long)validated.Invalid + discardedInvalid);
        // Keep invalid counts, but expose only sources attached to visible text.
        int beforeFilter = validated.Citations.Length;
        if (text.Contains('[', StringComparison.Ordinal))
        {
            string filtered = RemoveRedundantTails(text, sources, streaming);
            if (filtered != text)
            {
                validated = Validate(filtered, sources);
            }
        }
        string visible = CitationLine().Replace(validated.Text, string.Empty);
        if (visible != validated.Text)
        {
            validated = Validate(visible, sources);
        }

        string[] sentences = Sentences(visible).ToArray();
        marked |= sentences.Length > 0 && IsAbsence(sentences[0]);
        if (sources.IsEmpty || sentences.Length == 0 || marked && !sentences.Any(HasCitedFact))
        {
            return (string.Empty, [], invalid, AnswerOutcome.NoAnswer, beforeFilter);
        }

        return (streaming ? validated.Text : validated.Text.Trim(), validated.Citations, invalid,
            marked ? AnswerOutcome.Partial : AnswerOutcome.Completed, beforeFilter);
    }

    private static bool HasCitedFact(string sentence) =>
        CitationPattern().IsMatch(sentence) && InstructionWord().Count(sentence) >= 5 && !IsAbsence(sentence);

    private static bool IsAbsence(string sentence) =>
        DocumentContext().IsMatch(sentence) && MissingInformation().IsMatch(sentence);

    internal static IEnumerable<string> Sentences(string text)
    {
        int start = 0;
        foreach (Match end in SentenceEnd().Matches(text))
        {
            int next = end.Index + end.Length;
            string sentence = text[start..next].Trim();
            if (sentence.Length > 0)
            {
                yield return sentence;
            }
            start = next;
        }
        if (start < text.Length && !string.IsNullOrWhiteSpace(text[start..]))
        {
            yield return text[start..];
        }
    }

    private static string RemoveRedundantTails(string text, ImmutableArray<AnswerCitation> sources, bool streaming)
    {
        int start = 0;
        var result = new StringBuilder(text.Length);
        foreach (Match end in SentenceEnd().Matches(text))
        {
            var tail = end.Groups["tail"];
            int next = end.Index + end.Length;
            // Hold a possible first redundant label until the next chunk disambiguates it.
            var rest = text.AsSpan(next).TrimStart(" \t");
            bool pending = streaming && rest.IsEmpty;
            bool remove = tail.Success && (pending || CitationPattern().Count(tail.Value) >= 2) &&
                (rest.IsEmpty || rest[0] is '\r' or '\n') &&
                !Validate(text[start..end.Index], sources).Citations.IsEmpty;
            result.Append(text, start, (remove ? tail.Index : next) - start);
            start = next;
        }
        return result.Append(text, start, text.Length - start).ToString();
    }

    [GeneratedRegex(@"(?:\A|(?<=[\r\n]))[ \t]*(?:\[[0-9]+\][ \t,;]*)+[.!?…]*(?:\r?\n|\r|\z)")]
    private static partial Regex CitationLine();

    // Keep trailing labels with their claim. A list number or decimal point is not a stop.
    [GeneratedRegex(@"[\r\n]+|(?:(?<!\d)\.|(?<=\d)\.(?!\d)(?<!^[ \t]*\d+\.)|[!?…])[.!?…]*(?<tail>(?:[ \t]*\[[0-9, +–-]+\])+)?", RegexOptions.Multiline)]
    private static partial Regex SentenceEnd();

    private static HashSet<string> BuildInstructionPhrases()
    {
        string[] instructions =
        [
            AnswerPromptBuilder.Instructions(ru: true, brief: true),
            AnswerPromptBuilder.Instructions(ru: true, brief: false),
            AnswerPromptBuilder.Instructions(ru: false, brief: true),
            AnswerPromptBuilder.Instructions(ru: false, brief: false),
            // Also recognize the direct-answer preambles produced by the former numbered prompt.
            "Answer directly for the specified object and conditions.",
            "Есть прямой ответ для указанного объекта и условий — дай его со ссылкой [n] после каждого утверждения.",
            "The excerpts explicitly answer the question for the specified object and conditions: answer directly, citing each claim with [n]."
        ];
        var phrases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string sentence in instructions.SelectMany(instruction => instruction.Split('.')))
        {
            string[] words = Words(sentence);
            if (words.Length >= PhraseLength)
            {
                FullInstructions.Add(string.Join(' ', words));
            }
            for (int length = 2; length < PhraseLength && length <= words.Length; length++)
            {
                phrases.Add(string.Join(' ', words, 0, length));
            }
            for (int i = 0; i + PhraseLength <= words.Length; i++)
            {
                phrases.Add(string.Join(' ', words, i, PhraseLength));
            }
        }
        return phrases;
    }

    private static bool IsInstruction(string line)
    {
        string[] words = Words(line);
        if (words.Length < PhraseLength)
        {
            return InstructionPhrases.Contains(string.Join(' ', words));
        }
        for (int i = 0; i + PhraseLength <= words.Length; i++)
        {
            if (InstructionPhrases.Contains(string.Join(' ', words, i, PhraseLength)))
            {
                return true;
            }
        }
        return false;
    }

    private static string[] Words(string line) =>
        InstructionWord().Matches(line.Replace("[n]", "", StringComparison.OrdinalIgnoreCase))
            .Select(match => match.Value).ToArray();

    private static string HideIncompleteMarker(string text)
    {
        Match tail = MarkerTail().Match(text.TrimEnd());
        if (!tail.Success)
        {
            return text;
        }

        var word = tail.Groups[2].ValueSpan;
        bool prefix = tail.Groups[1].Success
            ? word.Length < "ANSWER".Length && "ANSWER".AsSpan().StartsWith(word, StringComparison.OrdinalIgnoreCase)
            : "PARTIAL".AsSpan().StartsWith(word, StringComparison.OrdinalIgnoreCase) ||
              "NO".AsSpan().StartsWith(word, StringComparison.OrdinalIgnoreCase);
        return prefix ? text[..tail.Index] : text;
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

        return (cleaned, citations.ToImmutable(), invalid);

        void AddInvalid(decimal count) => invalid = (int)Math.Min(int.MaxValue, invalid + count);
    }

    [GeneratedRegex(@"\[\s*([+-]?[0-9]+(?:\s*[-–]\s*[0-9]+)?(?:\s*,\s*[+-]?[0-9]+(?:\s*[-–]\s*[0-9]+)?)*)\s*\]", RegexOptions.CultureInvariant)]
    private static partial Regex CitationPattern();

    [GeneratedRegex(@"([+-]?[0-9]+)(?:\s*[-–]\s*([0-9]+))?", RegexOptions.CultureInvariant)]
    private static partial Regex CitationPart();

    [GeneratedRegex(@"\[[0-9+\s,–-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex IncompleteCitation();

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex InstructionWord();

    [GeneratedRegex(@"\b((?:NO|PARTIAL)\s*_\s*)?([a-z]*)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MarkerTail();

    [GeneratedRegex(@"\AANSWER[ \t]*(?:[\r\n]+|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnswerLine();

    [GeneratedRegex(@"\b(?:нет\s+(?:(?:прямой|точной|конкретной|никакой)\s+)?(?:информации|сведений|данных|описания|упоминания|ответа)|" +
        @"не\s+(?:содерж(?:ит|ат)|(?:описан|предусмотрен|указан|приведен|приведён|упомянут|определен|определён|представлен)(?:а|о|ы)?|упоминается|упоминаются|указывается|описывается|приводится|приводятся)|" +
        @"отсутству(?:ет|ют)|lacks|(?:is|are|was|were)\s+absent|" +
        @"no\s+(?:(?:direct|specific|explicit|relevant)\s+)?(?:information|details|mention|description|answer|data)|" +
        @"(?:does\s+not|do\s+not|doesn't|don't)\s+(?:contain|mention|specify|describe|provide|state|cover|include)|" +
        @"not\s+(?:explicitly\s+)?(?:described|specified|mentioned|provided|stated|covered|included|defined|found))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MissingInformation();

    [GeneratedRegex(@"\b(?:документ(?:е|ах|ы|а|ов)?|фрагмент(?:е|ах|ы|а|ов)?|предоставленн\p{L}+|" +
        @"руководств\p{L}*|материалах|источниках|documents?|excerpts?|fragments?|manual(?=\s+(?:lacks|does|contains|has|provides|includes|is|mentions|describes|states|reports)\b|[.,:]|\s*\[|$)|provided\s+(?:text|sources?|materials?|context|passages?))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DocumentContext();

    [GeneratedRegex(@"\bPARTIAL\s*_\s*ANSWER\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PartialMarker();

    [GeneratedRegex(@"\bNO\s*_\s*ANSWER\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoAnswerMarker();
}
