extern alias OpenXml;

using System.Globalization;
using System.Text.RegularExpressions;
using OpenXml::DocumentFormat.OpenXml.Wordprocessing;

namespace SmartFileSearch.DocumentProcessing.Docx;

internal sealed partial class DocxNumbering
{
    private readonly Dictionary<int, Sequence?> _sequences = [];
    private readonly Dictionary<string, (int Id, int Index)> _styleLevels = new(StringComparer.Ordinal);

    public DocxNumbering(Numbering? numbering)
    {
        if (numbering is null) return;

        var definitions = new Dictionary<int, Sequence>();
        foreach (var definition in numbering.Elements<AbstractNum>())
        {
            if (definition.AbstractNumberId?.Value is { } abstractId)
            {
                var levels = new LevelDefinition?[9];
                foreach (var level in definition.Elements<Level>())
                {
                    if (level.LevelIndex?.Value is >= 0 and < 9 and var index)
                    {
                        levels[index] = ReadLevel(level, index);
                    }
                }

                definitions.TryAdd(abstractId, new Sequence(levels, NewCounters()));
            }
        }

        foreach (var instance in numbering.Elements<NumberingInstance>())
        {
            if (instance.NumberID?.Value is not { } id || !_sequences.TryAdd(id, null) ||
                instance.AbstractNumId?.Val?.Value is not { } abstractId ||
                !definitions.TryGetValue(abstractId, out var definition))
            {
                continue;
            }

            var levels = (LevelDefinition?[])definition.Levels.Clone();
            bool hasStartOverride = false;
            foreach (var levelOverride in instance.Elements<LevelOverride>())
            {
                if (levelOverride.LevelIndex?.Value is not (>= 0 and < 9 and var index))
                {
                    continue;
                }

                var level = levelOverride.Level is { } replacement ? ReadLevel(replacement, index) : levels[index];
                if (level is not null && levelOverride.StartOverrideNumberingValue?.Val?.Value is { } start)
                {
                    level = level with { Start = start };
                    hasStartOverride = true;
                }

                levels[index] = level;
            }

            _sequences[id] = new Sequence(levels, hasStartOverride ? NewCounters() : definition.Counters);
            if (id <= 0) continue;
            for (int index = 0; index < levels.Length; index++)
            {
                if (levels[index]?.StyleId is { } styleId)
                {
                    _styleLevels.TryAdd(styleId, (id, index));
                }
            }
        }
    }

    public (int Id, int Index)? ResolveStyle(string? styleId, int? numberId, int? level)
    {
        if (numberId is { } id)
        {
            if (id <= 0) return null;
            if (styleId is not null && _sequences.GetValueOrDefault(id) is { } sequence)
            {
                int linkedIndex = Array.FindIndex(sequence.Levels, definition => definition?.StyleId == styleId);
                if (linkedIndex >= 0) return (id, linkedIndex);
            }

            return (id, level ?? 0);
        }

        return styleId is not null && _styleLevels.TryGetValue(styleId, out var linked) ? linked : null;
    }

    public string? NextLabel(int id, int index, (int Id, int Index)? styleNumbering)
    {
        var visible = FindLevel(id, index);
        string? label = null;
        if (visible is { } current)
        {
            Advance(current.Sequence, index, current.Level);
            if (current.Level.Decimal) label = RenderLabel(current.Sequence, current.Level.Template);
        }

        // Different numIds may share the same counters through their abstract numbering definition.
        if (styleNumbering is { } style && FindLevel(style.Id, style.Index) is { } linked &&
            (style.Index != index || !ReferenceEquals(visible?.Sequence.Counters, linked.Sequence.Counters)))
        {
            Advance(linked.Sequence, style.Index, linked.Level);
        }

        return label;
    }

    private (Sequence Sequence, LevelDefinition Level)? FindLevel(int id, int index) =>
        index is >= 0 and < 9 && _sequences.GetValueOrDefault(id) is { } sequence &&
        sequence.Levels[index] is { } level ? (sequence, level) : null;

    private static void Advance(Sequence sequence, int index, LevelDefinition level)
    {
        long[] counters = sequence.Counters;
        counters[index] = counters[index] == long.MinValue ? level.Start : counters[index] + 1;
        for (int deeper = index + 1; deeper < counters.Length; deeper++)
        {
            if (sequence.Levels[deeper]?.RestartAfter is { } after && index <= after)
            {
                counters[deeper] = long.MinValue;
            }
        }
    }

    private static string RenderLabel(Sequence sequence, string template) =>
        Placeholder().Replace(template, match =>
        {
            int referenced = match.ValueSpan[1] - '1';
            long counter = sequence.Counters[referenced];
            return (counter == long.MinValue ? sequence.Levels[referenced]?.Start ?? 1 : counter)
                .ToString(CultureInfo.InvariantCulture);
        });

    private static LevelDefinition ReadLevel(Level level, int index)
    {
        int? restart = level.LevelRestart?.Val?.Value;
        int? restartAfter = restart switch
        {
            0 => null,
            > 0 when restart <= index => restart - 1,
            _ => index > 0 ? index - 1 : null
        };
        return new LevelDefinition(level.StartNumberingValue?.Val?.Value ?? 0, restartAfter,
            level.NumberingFormat?.Val?.Value == NumberFormatValues.Decimal, level.LevelText?.Val?.Value ?? "",
            level.ParagraphStyleIdInLevel?.Val?.Value);
    }

    [GeneratedRegex("%[1-9]", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    private sealed record LevelDefinition(int Start, int? RestartAfter, bool Decimal, string Template, string? StyleId);

    private sealed record Sequence(LevelDefinition?[] Levels, long[] Counters);

    private static long[] NewCounters() => Enumerable.Repeat(long.MinValue, 9).ToArray();
}
