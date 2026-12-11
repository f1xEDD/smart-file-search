using System.Text;

namespace SmartFileSearch.DocumentProcessing.Pdf;

internal sealed class PdfRunningMargins
{
    private const int WindowSize = 5;
    private const double PositionTolerance = 5;
    private readonly List<PendingPage> _window = new(WindowSize);

    public void Add(PdfPageContent page)
    {
        var margins = new List<MarginLine>();
        // ADR 0001 §25: compare line bounds to the nearest edge across page sizes.
        double band = Math.Clamp(page.Height * 0.12, 60, 100);
        for (int index = 0; index < page.Lines.Count; index++)
        {
            PdfPageLine line = page.Lines[index];
            // TOC lines still count toward the page and region density checks.
            if (line.IsTableRow || line.IsTocLine)
            {
                continue;
            }

            double fromTop = page.Height - line.Region.Top;
            if (fromTop <= band || line.Region.Bottom <= band)
            {
                bool atTop = fromTop <= line.Region.Bottom;
                margins.Add(new MarginLine(index, NormalizeDigits(line.Text), atTop,
                    atTop ? fromTop : line.Region.Bottom));
            }
        }

        _window.Add(new PendingPage(page, margins));
        if (margins.Count == 0 || _window.Count < 3)
        {
            return;
        }

        foreach (MarginLine candidate in _window.SelectMany(buffered => buffered.Margins))
        {
            if (_window.Count(buffered => buffered.Margins.Any(line => Matches(candidate, line))) >= 3)
            {
                foreach (MarginLine match in _window.SelectMany(buffered => buffered.Margins)
                             .Where(line => Matches(candidate, line)))
                {
                    match.Repeated = true;
                }
            }
        }
    }

    public List<PdfPageContent> TakeReady(bool lastPage)
    {
        List<PdfPageContent> ready = [];
        for (int index = 0; index < _window.Count; index++)
        {
            PendingPage buffered = _window[index];
            if (buffered.Released)
            {
                continue;
            }

            if (!lastPage && buffered.Margins.Count != 0 && (index != 0 || _window.Count < WindowSize))
            {
                break;
            }

            buffered.Released = true;
            ready.Add(buffered.Page with { Lines = RemoveRepeated(buffered) });
            buffered.Page = buffered.Page with { Lines = [] };
        }

        if (_window.Count == WindowSize)
        {
            _window.RemoveAt(0);
        }

        return ready;
    }

    private static IReadOnlyList<PdfPageLine> RemoveRepeated(PendingPage buffered)
    {
        var removed = buffered.Margins.Where(line => line.Repeated).Select(line => line.Index).ToHashSet();
        if (removed.Count == 0)
        {
            return buffered.Page.Lines;
        }

        List<PdfPageLine> lines = [];
        bool startsBlock = true;
        for (int index = 0; index < buffered.Page.Lines.Count; index++)
        {
            PdfPageLine line = buffered.Page.Lines[index];
            startsBlock |= line.StartsBlock;
            if (!removed.Contains(index))
            {
                lines.Add(line with { StartsBlock = startsBlock });
                startsBlock = false;
            }
        }

        return lines;
    }

    private static bool Matches(MarginLine first, MarginLine second) =>
        first.AtTop == second.AtTop && Math.Abs(first.Position - second.Position) <= PositionTolerance &&
        string.Equals(first.Key, second.Key, StringComparison.OrdinalIgnoreCase);

    private static string NormalizeDigits(string text)
    {
        var normalized = new StringBuilder(text.Length);
        bool previousDigit = false;
        foreach (Rune rune in text.EnumerateRunes())
        {
            bool digit = Rune.IsDigit(rune);
            if (!digit || !previousDigit)
            {
                normalized.Append(digit ? "#" : rune.ToString());
            }

            previousDigit = digit;
        }

        return normalized.ToString();
    }

    private sealed class PendingPage(PdfPageContent page, List<MarginLine> margins)
    {
        public PdfPageContent Page { get; set; } = page;
        public List<MarginLine> Margins { get; } = margins;
        public bool Released { get; set; }
    }

    private sealed record MarginLine(int Index, string Key, bool AtTop, double Position)
    {
        public bool Repeated { get; set; }
    }
}

internal sealed record PdfPageContent(int Number, double Height, IReadOnlyList<PdfPageLine> Lines, bool IsScanned);
