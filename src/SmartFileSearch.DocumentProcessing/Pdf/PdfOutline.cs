using System.Collections.Immutable;
using System.Text.RegularExpressions;
using SmartFileSearch.Core.Extraction;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Outline;

namespace SmartFileSearch.DocumentProcessing.Pdf;

internal sealed partial class PdfOutline
{
    private readonly Dictionary<int, List<Bookmark>> _byPage = [];

    public PdfOutline(PdfDocument pdf)
    {
        try
        {
            if (pdf.TryGetBookmarks(out Bookmarks? bookmarks, allowContainerNode: true))
            {
                AddBookmarks(bookmarks.Roots, [], pdf.NumberOfPages);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The outline is optional. Even a partially read outline could assign incorrect sections.
            _byPage.Clear();
        }
    }

    public bool HasBookmarks => _byPage.Count > 0;

    public SectionPath CurrentPath { get; private set; } = new([]);

    public void SetPath(ImmutableArray<string> headings) => CurrentPath = new SectionPath(headings);

    public Dictionary<int, PdfOutlineAnchor> FindAnchors(int pageNumber, IReadOnlyList<PdfPageLine> lines)
    {
        Dictionary<int, PdfOutlineAnchor> anchors = [];
        if (!_byPage.TryGetValue(pageNumber, out List<Bookmark>? bookmarks))
        {
            return anchors;
        }

        if (lines.Count == 0)
        {
            SetPath(bookmarks[^1].Path);
            return anchors;
        }

        // Prefer a title present in the page text. If no line matches, apply the bookmark as
        // section metadata at its destination without inserting a synthetic line in the text.
        List<Bookmark> unmatched = [];
        HashSet<int> continuationLines = [];
        foreach (Bookmark bookmark in bookmarks)
        {
            string title = NormalizeTitle(bookmark.Path[^1]);
            var match = Enumerable.Range(0, lines.Count)
                .Where(CanMatch)
                .Select(index => (Index: index, LineCount: MatchLength(index, title)))
                .Where(candidate => candidate.LineCount > 0)
                .OrderBy(candidate => bookmark.Top is double top ? Math.Abs(lines[candidate.Index].Region.Top - top) : 0)
                .ThenBy(candidate => candidate.LineCount)
                .FirstOrDefault();
            if (match.LineCount > 0)
            {
                anchors[match.Index] = new PdfOutlineAnchor(bookmark.Path, match.LineCount);
                if (match.LineCount == 2)
                {
                    continuationLines.Add(match.Index + 1);
                }
            }
            else
            {
                unmatched.Add(bookmark);
            }
        }

        foreach (Bookmark bookmark in unmatched)
        {
            int destination = bookmark.Top is double y
                ? Enumerable.Range(0, lines.Count).FirstOrDefault(index => lines[index].Region.Bottom <= y + 4, lines.Count - 1)
                : 0;
            if (!continuationLines.Contains(destination) &&
                (!anchors.TryGetValue(destination, out PdfOutlineAnchor? existing) || existing.LineCount == 0))
            {
                anchors[destination] = new PdfOutlineAnchor(bookmark.Path, 0);
            }
        }

        return anchors;

        bool CanMatch(int index) =>
            !lines[index].IsTableRow && !anchors.ContainsKey(index) && !continuationLines.Contains(index);

        int MatchLength(int index, string title)
        {
            if (title.Length == 0)
            {
                return 0;
            }

            if (string.Equals(NormalizeTitle(lines[index].Text), title, StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }

            return index + 1 < lines.Count && CanMatch(index + 1) &&
                string.Equals(NormalizeTitle(lines[index].Text + " " + lines[index + 1].Text),
                    title, StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        }
    }

    private static string NormalizeTitle(string title) => LeadingSectionNumber().Replace(title, "");

    [GeneratedRegex(@"^[\s\p{P}]*(?:\p{Nd}+(?:[.\-]\p{Nd}+)*(?:[\s\p{P}]+|$))?")]
    private static partial Regex LeadingSectionNumber();

    // DOCX and Markdown apply the same section-number rule as PDF bookmarks.
    internal static bool IsNumberedSection(string text) => NumberedSection().IsMatch(text);

    [GeneratedRegex(@"^(?:\d{1,3}(?:\.\d+)*\.?|\p{L}(?:\.\d+)+)\s")]
    private static partial Regex NumberedSection();

    private void AddBookmarks(IReadOnlyList<BookmarkNode> nodes, ImmutableArray<string> parents, int pageCount)
    {
        foreach (BookmarkNode node in nodes)
        {
            string title = PdfPageLayout.Normalize(node.Title);
            ImmutableArray<string> path = parents;
            // ADR 0001 §26: numbered sections bypass unnumbered outline groups.
            if (IsNumberedSection(title))
            {
                while (path.Length > 0 && !IsNumberedSection(path[^1]))
                {
                    path = path.RemoveAt(path.Length - 1);
                }
            }

            if (title.Length > 0)
            {
                path = path.Add(title);
            }

            if (title.Length > 0 && node is DocumentBookmarkNode documentNode &&
                documentNode.PageNumber >= 1 && documentNode.PageNumber <= pageCount)
            {
                if (!_byPage.TryGetValue(documentNode.PageNumber, out List<Bookmark>? entries))
                {
                    entries = [];
                    _byPage.Add(documentNode.PageNumber, entries);
                }

                entries.Add(new Bookmark(path, documentNode.Destination.Coordinates.Top));
            }

            AddBookmarks(node.Children, path, pageCount);
        }
    }

    private sealed record Bookmark(ImmutableArray<string> Path, double? Top);
}

internal sealed record PdfOutlineAnchor(ImmutableArray<string> Path, int LineCount);
