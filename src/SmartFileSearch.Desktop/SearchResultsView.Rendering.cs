using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SmartFileSearch.Application.Preview;
using SmartFileSearch.Core.Extraction;

namespace SmartFileSearch.Desktop;

public sealed partial class SearchResultsView
{
    private static readonly IBrush SelectedPaper = Brush.Parse("#C3E2FF");
    private static readonly IBrush CitationPaper = Brush.Parse("#A0EACD");
    private static readonly IBrush QueryPaper = Brush.Parse("#FFDC70");
    private static readonly IBrush Ink = Brush.Parse("#132235");
    private static readonly IBrush GridLine = Brush.Parse("#BC8995A0");

    private Control Paragraph(DocumentPreview source, PreviewBlock block, PreviewMatch[] hits, Tile tile)
    {
        if (block.Kind == BlockKind.TableRow)
        {
            var row = new Grid();
            int offset = 0;
            foreach (int length in block.Style?.CellLengths ?? [block.Text.Length])
            {
                int column = row.ColumnDefinitions.Count;
                int span = block.Style?.Spans?.ElementAtOrDefault(column) ?? 1;
                row.ColumnDefinitions.Add(new ColumnDefinition(Math.Max(1, span), GridUnitType.Star));
                var border = new Border
                {
                    BorderThickness = new(1), BorderBrush = GridLine, Padding = new(7, 5),
                    Child = RichText(source, block, hits, offset, length)
                };
                Grid.SetColumn(border, column);
                row.Children.Add(border);
                offset += length + 3;
            }
            return row;
        }

        var text = RichText(source, block, hits, 0, block.Text.Length);
        tile.Anchor = hit =>
        {
            int position = hit?.Start ?? (int)Math.Clamp((source.Citation ?? source.Selection).CharStart - block.Offset,
                0, block.Text.Length);
            var line = text.TextLayout.HitTestTextPosition(position);
            return line.Y + line.Height / 2;
        };
        var body = new Grid { ColumnDefinitions = new("Auto,*"), Margin = new(block.Style?.Indent ?? 0, 0, 0, 0) };
        if (block.Style?.Marker is { } marker)
            body.Children.Add(new TextBlock { Text = marker, Margin = new(0, 0, 8, 0) });
        Grid.SetColumn(text, 1);
        body.Children.Add(text);
        if (source.Citation is not null && block.Offset < source.Citation.CharEnd &&
            block.Offset + block.Text.Length > source.Citation.CharStart)
            return new Border { BorderBrush = Brush.Parse("#4899DB"), BorderThickness = new(3, 0, 0, 0),
                Padding = new(6, 0, 0, 0), Child = body };
        return body;
    }

    internal static bool HasContrast(Color foreground, Color background)
    {
        static double Linear(byte channel)
        {
            double c = channel / 255d;
            return c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
        }
        static double Luminance(Color c) => .2126 * Linear(c.R) + .7152 * Linear(c.G) + .0722 * Linear(c.B);
        double a = Luminance(foreground), b = Luminance(background);
        return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05) >= 4.5;
    }

    private CopyTextBlock RichText(DocumentPreview source, PreviewBlock block, PreviewMatch[] hits, int start, int length)
    {
        var text = new CopyTextBlock
        {
            IsTabStop = false,
            TextWrapping = TextWrapping.Wrap, FontSize = block.Heading is int level ? Math.Max(16, 26 - level * 2) : 15,
            FontWeight = block.Heading is null ? FontWeight.Normal : FontWeight.Bold,
            TextAlignment = block.Style?.Alignment switch
            {
                "center" => TextAlignment.Center, "right" or "end" => TextAlignment.Right,
                "both" => TextAlignment.Justify, _ => TextAlignment.Left
            }
        };
        var runs = (block.Style?.Runs ?? []).OrderBy(r => r.Start).ToArray();
        var paper = (SourceScroll.Background as ISolidColorBrush)?.Color;
        List<PreviewRun> active = [];
        int runIndex = 0, hitIndex = 0;
        int end = start + length;
        SortedSet<int> cuts = [start, end];
        foreach (var hit in hits) Cut(hit.Start, hit.End);
        foreach (var run in runs) Cut(run.Start, run.End);
        Cut(source.Selection.CharStart - block.Offset, source.Selection.CharEnd - block.Offset);
        if (source.Citation is { } citation) Cut(citation.CharStart - block.Offset, citation.CharEnd - block.Offset);
        int cursor = start;
        foreach (int next in cuts)
        {
            if (next == cursor) continue;
            var run = new Run(block.Text[cursor..next]);
            bool code = block.Kind == BlockKind.CodeBlock;
            active.RemoveAll(r => r.End <= cursor);
            while (runIndex < runs.Length && runs[runIndex].Start <= cursor)
            {
                var style = runs[runIndex++];
                if (style.End > cursor) active.Add(style);
            }
            foreach (var style in active)
            {
                if (style.Bold) run.FontWeight = FontWeight.Bold;
                if (style.Italic) run.FontStyle = FontStyle.Italic;
                if (style.Underline) run.TextDecorations = TextDecorations.Underline;
                if (style.Strike) run.TextDecorations = TextDecorations.Strikethrough;
                if (style.Color is { Length: 6 } color && Color.TryParse("#" + color, out var value) &&
                    paper is { } background && HasContrast(value, background))
                    run.Foreground = new SolidColorBrush(value);
                code |= style.Code;
            }
            if (code) run.FontFamily = new FontFamily("Consolas, Menlo, DejaVu Sans Mono, monospace");
            long position = block.Offset + cursor;
            bool selected = position >= source.Selection.CharStart && position < source.Selection.CharEnd;
            bool cited = position >= source.Citation?.CharStart && position < source.Citation?.CharEnd;
            while (hitIndex < hits.Length && hits[hitIndex].End <= cursor) hitIndex++;
            bool match = hitIndex < hits.Length && hits[hitIndex].Start <= cursor;
            if (selected || cited || match)
            {
                run.Background = match ? QueryPaper : cited ? CitationPaper : SelectedPaper;
                run.Foreground = Ink;
            }
            text.Inlines!.Add(run);
            cursor = next;
        }
        return text;

        void Cut(long left, long right)
        {
            if (left > start && left < end) cuts.Add((int)left);
            if (right > start && right < end) cuts.Add((int)right);
        }
    }

    private void ShowPage(PreviewPage page, Tile tile)
    {
        double scale = _zoom == 0 ? _width / page.Width : _zoom * 96 / 72;
        tile.Host.Width = page.Width * scale;
        if (tile.Images.Count == 0) tile.Images.Add(CopyPixels(page));
        var bitmap = tile.Images[0];
        tile.Page = page with { Pixels = [] };
        var surface = new Grid { Height = page.Height * scale };
        surface.Children.Add(new Image { Source = bitmap, Stretch = Stretch.Fill });
        surface.Children.Add(new Overlay(page.Marks, scale));
        surface.ContextMenu = PageMenu(page.Text);
        tile.Host.Child = surface;
        var marks = page.Marks;
        tile.Anchor = hit =>
        {
            var mark = marks.FirstOrDefault(m => hit is { } h ? m.Hit == h.Start : m.Cited);
            if (mark.Height == 0) mark = marks.FirstOrDefault(m => m.Selected);
            tile.HorizontalAnchor = mark.X * scale;
            return mark.Height > 0 ? (mark.Y + mark.Height / 2) * scale : surface.Height / 2;
        };
    }

    private static Bitmap CopyPixels(PreviewPage page)
    {
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(page.Pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Opaque, handle.AddrOfPinnedObject(),
                new PixelSize(page.PixelWidth, page.PixelHeight), new Vector(96, 96), page.PixelWidth * 4);
        }
        finally { handle.Free(); }
    }

    private sealed class Overlay(PageMark[] marks, double scale) : Control
    {
        private static readonly IBrush Blue = Brush.Parse("#544294FA");
        private static readonly IBrush Green = Brush.Parse("#6000BA71");
        private static readonly IBrush Yellow = Brush.Parse("#70FFC000");

        public override void Render(DrawingContext context)
        {
            // Unite adjacent glyphs on a baseline, keeping separate columns and hits distinct.
            for (int i = 0; i < marks.Length;)
            {
                var mark = marks[i++];
                var rect = new Rect(mark.X, mark.Y, mark.Width, mark.Height);
                while (i < marks.Length)
                {
                    var next = marks[i];
                    if (next.Selected != mark.Selected || next.Cited != mark.Cited || next.Hit != mark.Hit ||
                        next.X < rect.Left || next.X > rect.Right + rect.Height * .65 ||
                        next.Y >= rect.Bottom || next.Y + next.Height <= rect.Top) break;
                    rect = rect.Union(new Rect(next.X, next.Y, next.Width, next.Height));
                    i++;
                }
                var area = new Rect(rect.X * scale, rect.Y * scale - 2, rect.Width * scale, rect.Height * scale + 4);
                context.FillRectangle(mark.Hit >= 0 ? Yellow : mark.Cited ? Green : Blue, area);
                if (mark.Selected && mark.Cited)
                    context.FillRectangle(Blue, new Rect(area.Left, area.Bottom, area.Width, 2));
            }
        }
    }
}
