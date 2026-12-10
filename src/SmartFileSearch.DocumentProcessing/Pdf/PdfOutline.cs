using System.Collections.Immutable;
using SmartFileSearch.Core.Extraction;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Outline;

namespace SmartFileSearch.DocumentProcessing.Pdf;

internal sealed class PdfOutline
{
    private readonly Dictionary<int, List<Bookmark>> _byPage = [];

    public PdfOutline(PdfDocument pdf)
    {
        if (pdf.TryGetBookmarks(out Bookmarks? bookmarks, allowContainerNode: true))
        {
            AddBookmarks(bookmarks.Roots, [], pdf.NumberOfPages);
        }
    }

    public bool HasBookmarks => _byPage.Count > 0;

    public SectionPath CurrentPath { get; private set; } = new([]);

    public void SetPath(ImmutableArray<string> headings) => CurrentPath = new SectionPath(headings);

    public void TrimPath(int length)
    {
        if (CurrentPath.Headings.Length > length)
        {
            SetPath(CurrentPath.Headings[..length]);
        }
    }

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
        foreach (Bookmark bookmark in bookmarks)
        {
            int matchingLine = Enumerable.Range(0, lines.Count)
                .Where(index => !lines[index].IsTableRow && !anchors.ContainsKey(index) &&
                    string.Equals(lines[index].Text, bookmark.Path[^1], StringComparison.OrdinalIgnoreCase))
                .OrderBy(index => bookmark.Top is double top ? Math.Abs(lines[index].Region.Top - top) : 0)
                .FirstOrDefault(-1);
            if (matchingLine >= 0)
            {
                anchors[matchingLine] = new PdfOutlineAnchor(bookmark.Path, true);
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
            if (!anchors.TryGetValue(destination, out PdfOutlineAnchor? existing) || !existing.MatchesTitle)
            {
                anchors[destination] = new PdfOutlineAnchor(bookmark.Path, false);
            }
        }

        return anchors;
    }

    private void AddBookmarks(IReadOnlyList<BookmarkNode> nodes, ImmutableArray<string> parents, int pageCount)
    {
        foreach (BookmarkNode node in nodes)
        {
            string title = PdfPageLayout.Normalize(node.Title);
            ImmutableArray<string> path = title.Length == 0 ? parents : parents.Add(title);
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

internal sealed record PdfOutlineAnchor(ImmutableArray<string> Path, bool MatchesTitle);
