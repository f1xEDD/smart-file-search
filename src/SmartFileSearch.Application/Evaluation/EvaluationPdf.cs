using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Outline;
using UglyToad.PdfPig.Outline.Destinations;
using UglyToad.PdfPig.Writer;

namespace SmartFileSearch.Application.Evaluation;

public static class EvaluationPdf
{
    public static async Task GenerateFromSourceAsync(string source, CorpusLayout layout, string destination, string fontPath,
        CancellationToken cancellationToken)
    {
        if (Path.GetExtension(source).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            var settings = await EvaluationFiles.ReadAsync<GeneratedPdfSettings>(source, cancellationToken)
                .ConfigureAwait(false);
            if (settings.Pages <= 0)
            {
                throw new EvaluationDataException($"Page count must be positive in '{source}'.");
            }

            await GenerateLargeAsync(destination, settings.Pages, settings.Seed, fontPath, cancellationToken).ConfigureAwait(false);
            return;
        }

        await using var stream = File.Open(destination, FileMode.Create, FileAccess.ReadWrite);
        using var builder = new PdfDocumentBuilder(stream, disposeStream: false) { IncludeDocumentInformation = false };
        var font = await LoadFontAsync(builder, fontPath, cancellationToken).ConfigureAwait(false);
        var chapters = new List<BookmarkNode>();
        PdfPageBuilder? page = null;
        int pageNumber = 0;
        double y = 0;
        int row = 0;
        int columnIndex = 0;
        await foreach (string line in File.ReadLinesAsync(source, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool headingLine = line.StartsWith("# ", StringComparison.Ordinal);
            if (headingLine || page is null || (layout == CorpusLayout.Tables && y < 55))
            {
                page = builder.AddPage(PageSize.A4);
                pageNumber++;
                y = 755;
                row = 0;
                columnIndex = 0;
            }

            if (headingLine)
            {
                string heading = line[2..];
                AddText(page, font, heading, 46, y, 17);
                chapters.Add(new DocumentBookmarkNode(heading, 0,
                    new ExplicitDestination(pageNumber, ExplicitDestinationType.FitPage,
                        ExplicitDestinationCoordinates.Empty), []));
                y -= 42;
                continue;
            }

            switch (layout)
            {
                case CorpusLayout.Plain:
                case CorpusLayout.Columns:
                    double width = layout == CorpusLayout.Columns ? 220 : 500;
                    foreach (string visualLine in Wrap(page, font, line, width))
                    {
                        if (y < 55)
                        {
                            if (layout == CorpusLayout.Columns && columnIndex == 0)
                            {
                                columnIndex = 1;
                            }
                            else
                            {
                                page = builder.AddPage(PageSize.A4);
                                pageNumber++;
                                columnIndex = 0;
                            }
                            y = 713;
                        }
                        AddText(page, font, visualLine, columnIndex == 0 ? 46 : 325, y, 9);
                        y -= 14;
                    }
                    break;
                case CorpusLayout.Tables:
                    var cells = Cells(line, 3);
                    if (row == 0)
                    {
                        page.DrawLine(new PdfPoint(46, y + 8), new PdfPoint(549, y + 8), 1);
                    }

                    double[] stops = [46, 130, 405, 549];
                    for (int column = 0; column < cells.Length; column++)
                    {
                        AddText(page, font, cells[column], stops[column] + 8, y, 8);
                    }
                    foreach (double x in stops)
                    {
                        page.DrawLine(new PdfPoint(x, y + 8), new PdfPoint(x, y - 10), 1);
                    }
                    page.DrawLine(new PdfPoint(46, y - 10), new PdfPoint(549, y - 10), 1);
                    y -= 18;
                    row++;
                    break;
            }
        }

        if (chapters.Count > 0)
        {
            builder.Bookmarks = new Bookmarks(chapters);
        }

        builder.Build();
        RemoveRandomTrailerId(stream);
    }

    internal const int MarkerPage = 1427;
    internal const string Marker = "violet beacon requires manual reset";
    internal const int DefaultPages = 1500;
    internal const int DefaultSeed = 9327;

    internal static Task GenerateLargeAsync(string path, int pages, int seed, string fontPath,
        CancellationToken cancellationToken) => GenerateLargeAsync(path, pages, seed, fontPath, false, cancellationToken);

    internal static async Task GenerateLargeAsync(string path, int pages, int seed, string fontPath, bool uniquePages,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pages);
        await using var stream = File.Open(path, FileMode.Create, FileAccess.ReadWrite);
        using var builder = new PdfDocumentBuilder(stream, disposeStream: false) { IncludeDocumentInformation = false };
        var font = await LoadFontAsync(builder, fontPath, cancellationToken).ConfigureAwait(false);
        for (int number = 1; number <= pages; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = builder.AddPage(PageSize.A4);
            // Use a page-numbered title at a fixed offset to exercise running-margin detection.
            AddText(page, font, FormattableString.Invariant($"Coastal station log {number:D4}"), 38, 755, 15);
            for (int line = 0; line < 33; line++)
            {
                string entry;
                if (number == MarkerPage && line == 7)
                {
                    entry = $"The {Marker} after the second lamp flashes twice at dusk.";
                }
                else
                {
                    int template = (int)((unchecked((uint)seed) + (uint)number + (uint)line) % Statements.Length);
                    int code = 4100 + (number + line) % 10;
                    entry = uniquePages && line == 5
                        ? FormattableString.Invariant($"Log {number:D4}. SON-{code}: {Statements[template]}")
                        : FormattableString.Invariant($"SON-{code}: {Statements[template]}");
                }

                AddText(page, font, entry, 38, 726 - 20.5 * line, 8);
            }
        }

        builder.Build();
        RemoveRandomTrailerId(stream);
    }

    private static void RemoveRandomTrailerId(FileStream stream)
    {
        // PdfPig writes a fresh pair of GUIDs into every trailer. The identifier is
        // optional for these unencrypted fixtures. Blank its entry at the same
        // length so all existing PDF offsets still describe the generated bytes.
        Span<byte> tail = stackalloc byte[(int)Math.Min(512, stream.Length)];
        long position = stream.Seek(-tail.Length, SeekOrigin.End);
        stream.ReadExactly(tail);
        int trailer = tail.LastIndexOf("\ntrailer\n"u8);
        int id = trailer < 0 ? -1 : tail[trailer..].IndexOf("/ID ["u8);
        if (id < 0)
        {
            throw new InvalidDataException("The generated PDF trailer has no file identifier.");
        }

        id += trailer;
        int end = tail[id..].IndexOf((byte)']');
        if (end < 0)
        {
            throw new InvalidDataException("The generated PDF file identifier is incomplete.");
        }

        var entry = tail.Slice(id, end + 1);
        entry.Fill((byte)' ');
        stream.Position = position + id;
        stream.Write(entry);
    }

    private static readonly string[] Statements =
    [
        "The harbor crew records the depth of the basin before each evening watch begins.",
        "Replace the cracked cable sleeve when tidal readings drift away from the reference.",
        "A sealed gauge records pressure at the intake during the morning inspection round.",
        "The mooring sensor compares a clean sample with the archived readings from spring.",
        "Radio silence near the outer buoy requires a separate entry in the coastal log.",
        "Inspect the ballast chamber and record the valve position before leaving the deck.",
        "Each sonar pulse follows a timed interval so operators can identify the nearest reef."
    ];

    private static async Task<PdfDocumentBuilder.AddedFont> LoadFontAsync(PdfDocumentBuilder builder, string fontPath,
        CancellationToken cancellationToken) => builder.AddTrueTypeFont(
        await File.ReadAllBytesAsync(fontPath, cancellationToken).ConfigureAwait(false));

    private static IEnumerable<string> Wrap(PdfPageBuilder page, PdfDocumentBuilder.AddedFont font, string line,
        double width)
    {
        string current = "";
        foreach (string word in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = current.Length == 0 ? word : $"{current} {word}";
            if (current.Length > 0 && page.MeasureText(candidate, 9, new PdfPoint(0, 0), font)[^1].BoundingBox.Right > width)
            {
                yield return current;
                current = word;
            }
            else
            {
                current = candidate;
            }
        }
        if (current.Length > 0)
        {
            yield return current;
        }
    }

    private static string[] Cells(string line, int count)
    {
        string[] cells = line.Split('|', StringSplitOptions.TrimEntries);
        return cells.Length == count ? cells : throw new EvaluationDataException($"Expected {count} cells in a PDF source row.");
    }

    private static void AddText(PdfPageBuilder page, PdfDocumentBuilder.AddedFont font, string value,
        double x, double y, double size)
    {
        if (value.Length > 0)
        {
            page.AddText(value, size, new PdfPoint(x, y), font);
        }
    }

    internal sealed record GeneratedPdfSettings(int Pages, int Seed);
}

