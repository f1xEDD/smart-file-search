using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Desktop;

public sealed class HighlightedText : TextBlock
{
    public static readonly StyledProperty<SearchResult?> ResultProperty =
        AvaloniaProperty.Register<HighlightedText, SearchResult?>(nameof(Result));
    public static readonly StyledProperty<IBrush?> MarkBrushProperty =
        AvaloniaProperty.Register<HighlightedText, IBrush?>(nameof(MarkBrush));
    public static readonly StyledProperty<IBrush?> MarkInkBrushProperty =
        AvaloniaProperty.Register<HighlightedText, IBrush?>(nameof(MarkInkBrush));

    static HighlightedText() => AffectsMeasure<HighlightedText>(ResultProperty, MarkBrushProperty, MarkInkBrushProperty);

    private (SearchResult? Result, double Width, Typeface Typeface, double Size, IBrush? Mark, IBrush? Ink) _lastLayout;

    protected override Type StyleKeyOverride => typeof(TextBlock);

    public SearchResult? Result
    {
        get => GetValue(ResultProperty);
        set => SetValue(ResultProperty, value);
    }

    public IBrush? MarkBrush
    {
        get => GetValue(MarkBrushProperty);
        set => SetValue(MarkBrushProperty, value);
    }

    public IBrush? MarkInkBrush
    {
        get => GetValue(MarkInkBrushProperty);
        set => SetValue(MarkInkBrushProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        var key = (Result, availableSize.Width, typeface, FontSize, MarkBrush, MarkInkBrush);
        if (key != _lastLayout)
        {
            _lastLayout = key;
            Inlines!.Clear();
            if (Result is { } result)
            {
                var range = MaxLines == 3 ? SnippetWindow(result, typeface, availableSize.Width) : new(0, result.Text.Length);
                foreach (var part in Split(result, range))
                {
                    var run = new Run(part.Text);
                    if (part.Marked)
                    {
                        run.Background = MarkBrush;
                        run.Foreground = MarkInkBrush;
                    }

                    Inlines.Add(run);
                }
            }
        }

        return base.MeasureOverride(availableSize);
    }

    private TextRange SnippetWindow(SearchResult result, Typeface typeface, double width)
    {
        var snippet = result.SnippetRange;
        string text = result.Text[snippet.Start..snippet.End];
        // Reserve space for the ellipses that frame an excerpt.
        using var layout = new TextLayout(text, typeface, FontSize, Foreground,
            textWrapping: TextWrapping.WrapWithOverflow, maxWidth: Math.Max(FontSize, width - 2 * FontSize));
        int[] starts = new int[layout.TextLines.Count + 1];
        for (int line = 0; line < layout.TextLines.Count; line++)
        {
            starts[line + 1] = Math.Min(text.Length, starts[line] + layout.TextLines[line].Length);
        }

        return DensestWindow(result, starts);
    }

    internal static TextRange DensestWindow(SearchResult result, IReadOnlyList<int> starts)
    {
        var snippet = result.SnippetRange;
        if (starts.Count <= 4)
        {
            return snippet;
        }

        int bestCount = -1;
        int bestStart = snippet.Start;
        int bestEnd = snippet.End;
        for (int line = 0; line + 3 < starts.Count; line++)
        {
            int start = snippet.Start + starts[line];
            int end = snippet.Start + starts[line + 3];
            int matches = result.Highlights.Count(hit => hit.Start >= start && hit.End <= end && hit.End > hit.Start);
            if (matches > bestCount)
            {
                bestCount = matches;
                bestStart = start;
                bestEnd = end;
            }
        }

        while (bestStart < bestEnd && char.IsWhiteSpace(result.Text[bestStart]))
        {
            bestStart++;
        }

        while (bestEnd > bestStart && char.IsWhiteSpace(result.Text[bestEnd - 1]))
        {
            bestEnd--;
        }

        return new(bestStart, bestEnd);
    }

    internal static IEnumerable<(string Text, bool Marked)> Split(SearchResult result, TextRange range)
    {
        int cursor = range.Start;
        if (cursor > 0)
        {
            yield return ("…", false);
        }

        foreach (var highlight in result.Highlights)
        {
            int start = Math.Max(cursor, highlight.Start);
            int end = Math.Min(range.End, highlight.End);
            if (start >= end)
            {
                continue;
            }

            if (cursor < start)
            {
                yield return (result.Text[cursor..start], false);
            }

            yield return (result.Text[start..end], true);
            cursor = end;
        }

        if (cursor < range.End)
        {
            yield return (result.Text[cursor..range.End], false);
        }

        if (range.End < result.Text.Length)
        {
            yield return ("…", false);
        }
    }
}
