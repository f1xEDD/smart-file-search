using UglyToad.PdfPig.Exceptions;
using System.Security.Cryptography;
using System.Text;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using SmartFileSearch.DocumentProcessing.Docx;
using SmartFileSearch.DocumentProcessing.Markdown;
using SmartFileSearch.DocumentProcessing.Text;
using SmartFileSearch.Search.Analysis;
using SmartFileSearch.Search.Ranking;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using DocumentRecord = SmartFileSearch.Core.Documents.DocumentRecord;
using Format = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Application.Preview;

public sealed class FigureTooLargeException : NotSupportedException;

public sealed record PreviewBlock(int Index, long Offset, string Text, BlockKind Kind, int? Heading, PreviewStyle? Style);
public readonly record struct PreviewMatch(int Index, int Start, int End);
public readonly record struct PageMark(double X, double Y, double Width, double Height, bool Selected, bool Cited, int Hit);
public sealed record PreviewPage(double Width, double Height, int PixelWidth, int PixelHeight, byte[] Pixels, PageMark[] Marks)
{
    internal int Number { get; init; }
    public string Text { get; internal init; } = "";
    internal List<(int Start, Letter Letter)> Glyphs { get; init; } = [];
    internal PreviewMatch[] Hits { get; init; } = [];
}

public sealed class PreviewException(bool encrypted) : Exception
{
    public bool Encrypted { get; } = encrypted;
}

public sealed class DocumentPreview
{
    private readonly IPdfRasterizer? _rasterizer;
    private readonly PreviewBlocks _blocks;
    public long Offset(int index) => _blocks.Offset(index);
    private readonly string _path;
    private readonly HashSet<string> _terms;
    private readonly ParsedQuery? _query;
    private readonly SearchResult _result;
    private readonly string _queryText;
    private DateTime _modified;
    private DocumentRecord? _record;
    private string _digest = "";
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Completion { get; private set; } = Task.CompletedTask;
    private readonly SearchResult? _citation;

    private DocumentPreview(IPdfRasterizer? rasterizer, string path, Format format, string query, SearchResult result,
        SearchResult? citation, ParsedQuery? expanded, CancellationToken lifetime)
    {
        _queryText = query;
        _query = expanded;
        _blocks = new(lifetime);
        _rasterizer = rasterizer;
        _path = path;
        Format = format;
        _result = result;
        _citation = citation;
        var forms = result.Explanation.ConceptMatches.Select(match => match.MatchedForm);
        _terms = TextAnalyzer.Analyze(string.Join(' ', forms.Prepend(query)), SearchFields.Lemma)
            .Select(token => token.Term).ToHashSet(StringComparer.Ordinal);
    }

    public bool IsCurrent(DocumentRecord record)
    {
        if (_digest != record.ContentSha256 || _path != DocumentLibrary.TryGetExistingSourcePath(record.FilePath)) return false;
        var file = new FileInfo(_path);
        return file.Exists && file.Length == record.SizeBytes && file.LastWriteTimeUtc == _modified;
    }

    public async Task<DocumentPreview> SelectAsync(string query, SearchResult result, SearchResult? citation,
        SearchResponse? response, CancellationToken cancellationToken)
    {
        long anchor = (citation ?? result).Location.CharStart;
        if (Format != Format.Pdf && !Completion.IsCompleted && anchor >= Offset(Blocks.Count - 1))
            await Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        var next = new DocumentPreview(this, query, result, citation, response?.PreviewQuery, cancellationToken);
        if (Format == Format.Pdf)
            next.Target = Math.Clamp(((citation ?? result).Location.PageStart ?? 1) - 1, 0, Blocks.Count - 1);
        else
        {
            int low = 0, high = Blocks.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (Offset(middle) <= anchor) low = middle + 1;
                else high = middle;
            }
            next.Target = Math.Max(0, low - 1);
        }
        return next;
    }

    private DocumentPreview(DocumentPreview previous, string query, SearchResult result, SearchResult? citation,
        ParsedQuery? expanded, CancellationToken token)
        : this(previous._rasterizer, previous._path, previous.Format, query, result, citation, expanded, token)
    {
        _blocks = previous._blocks;
        _modified = previous._modified;
        _record = previous._record;
        _digest = previous._digest;
        Completion = previous.Completion;
        Matches = query == previous._queryText && expanded == previous._query
            ? previous.Matches : ScanAsync(token);
    }

    public Format Format { get; }
    public IReadOnlyList<PreviewBlock> Blocks => _blocks;
    public int Target { get; private set; }
    public SourceLocation Selection => _result.Location;
    public SourceLocation? Citation => _citation?.Location;
    public Task<PreviewMatch[]> Matches { get; private set; } = Task.FromResult<PreviewMatch[]>([]);

    public static Task<DocumentPreview?> OpenAsync(DocumentRecord record, string query, SearchResult result,
        SearchResult? citation, CancellationToken cancellationToken) =>
        OpenAsync(record, query, result, citation, null, cancellationToken);

    public static Task<DocumentPreview?> OpenAsync(DocumentRecord record, string query, SearchResult result,
        SearchResult? citation, SearchResponse? response, CancellationToken cancellationToken) =>
        OpenAsync(record, query, result, citation, response, null, cancellationToken);

    public static Task<DocumentPreview?> OpenAsync(DocumentRecord record, string query, SearchResult result,
        SearchResult? citation, SearchResponse? response, string? dataDirectory, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        bool verified = false;
        try
        {
            if (DocumentLibrary.TryGetExistingSourcePath(record.FilePath) is not { } path) return null;
            await using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var modified = File.GetLastWriteTimeUtc(file.SafeFileHandle);
            if (file.Length != record.SizeBytes) return null;
            byte[] digest = await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false);
            if (!Convert.ToHexString(digest).Equals(record.ContentSha256, StringComparison.OrdinalIgnoreCase)) return null;

            verified = true;
            var rasterizer = record.Format == Format.Pdf ? new PdfRasterizer(file,
                dataDirectory ?? new Infrastructure.Storage.StoragePaths().DataDirectory, cancellationToken) : null;
            if (rasterizer is not null) cancellationToken.Register(static state => ((IPdfRasterizer)state!).Dispose(), rasterizer);
            var preview = new DocumentPreview(rasterizer, path, record.Format, query, result, citation,
                response?.PreviewQuery, cancellationToken) { _record = record, _modified = modified, _digest = record.ContentSha256 };
            if (rasterizer is not null)
            {
                int pages = rasterizer.PageCount;
                if (pages == 0) throw new InvalidDataException();
                for (int i = 0; i < pages; i++)
                    preview._blocks.Add(new(i, 0, "", BlockKind.Paragraph, null, null));
                preview.Target = Math.Clamp((preview.Citation?.PageStart ?? result.Location.PageStart ?? 1) - 1, 0, pages - 1);
            }
            else
            {
                preview.Completion = Task.Run(() => preview.ReadTextAsync(cancellationToken), cancellationToken);
                await Task.WhenAny(preview.Completion, preview._ready.Task).ConfigureAwait(false);
                if (preview.Completion.IsCompleted) await preview.Completion.ConfigureAwait(false);
            }
            preview.Matches = preview.ScanAsync(cancellationToken);
            return preview;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (!verified) return null;
            throw new PreviewException(e is PdfDocumentEncryptedException);
        }
    }, cancellationToken);

    private Task<PreviewMatch[]> ScanAsync(CancellationToken token) => Task.Run(async () =>
    {
        await Completion.ConfigureAwait(false);
        return FindAll(token);
    }, token);

    private async Task ReadTextAsync(CancellationToken cancellationToken)
    {
        long offset = 0;
        IDocumentExtractor extractor = Format switch
        {
            Format.Docx => new DocxDocumentExtractor { Preview = Add },
            Format.Markdown => new MarkdownDocumentExtractor { Preview = Add },
            _ => new TxtDocumentExtractor()
        };
        await using var source = await extractor.ExtractAsync(_path, null, cancellationToken).ConfigureAwait(false);
        await foreach (var block in source.ReadBlocksAsync(cancellationToken).ConfigureAwait(false))
            if (Format == Format.Txt) Add(block.Text, BlockKind.CodeBlock, null, null);

        void Add(string text, BlockKind kind, int? heading, PreviewStyle? style)
        {
            long anchor = Citation?.CharStart ?? Selection.CharStart;
            if (offset <= anchor && text.Length != 0) Target = _blocks.Count;
            if (text.Length != 0 || style?.PageBreak == true)
            {
                _blocks.Add(new(_blocks.Count, offset, text, kind, heading, style is null ? null : style with { Images = null }));
                if (text.Length != 0) offset += text.Length + 1;
            }
            // Publish the first viewport as soon as the target and a look-ahead are available.
            if (Format == Format.Docx && offset > anchor && _blocks.Count > Target + 32) _ready.TrySetResult();
            foreach (string image in style?.Images ?? [])
                _blocks.Add(new(_blocks.Count, offset, "", BlockKind.Paragraph, null, new([], Images: [image])));
        }
    }

    public Stream OpenImage(string reference, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Format == Format.Docx)
        {
            if (_record is null || !IsCurrent(_record)) throw new IOException();
            using var package = File.OpenRead(_path);
            if (package.Length != _record.SizeBytes || File.GetLastWriteTimeUtc(package.SafeFileHandle) != _modified)
                throw new IOException();
            try { return PreviewImage.Open(package, reference, cancellationToken); }
            catch (ImageTooLargeException) { throw new FigureTooLargeException(); }
        }
        string directory = Path.GetDirectoryName(_path)!;
        string decoded = Uri.UnescapeDataString(reference);
        if (Path.IsPathRooted(decoded) || decoded.Contains(':') || decoded.Split('/', '\\').Contains(".."))
            throw new InvalidDataException();
        string? path = DocumentLibrary.TryGetExistingSourcePath(Path.Combine(directory, decoded));
        if (path is null || Path.GetRelativePath(directory, path).StartsWith("..", StringComparison.Ordinal) ||
            Path.IsPathRooted(Path.GetRelativePath(directory, path)))
            throw new InvalidDataException();
        if (new FileInfo(path).Length > 32 * 1024 * 1024) throw new FigureTooLargeException();
        return File.OpenRead(path);
    }

    public PreviewMatch[] Find(int index, string text, CancellationToken cancellationToken)
    {
        using var matcher = _query is null ? null : new PreviewMatcher(_query, cancellationToken);
        return Find(index, text, matcher, cancellationToken);
    }

    private PreviewMatch[] Find(int index, string text, PreviewMatcher? matcher, CancellationToken cancellationToken)
    {
        if (matcher is not null)
            return [.. matcher.Find(text, cancellationToken).Select(range => new PreviewMatch(index, range.Start, range.End))];
        List<PreviewMatch> hits = [];
        foreach (var token in TextAnalyzer.Analyze(text, SearchFields.Lemma))
        {
            if (!_terms.Contains(token.Term)) continue;
            if (hits.Count > 0 && hits[^1].End > token.StartOffset)
                hits[^1] = hits[^1] with { End = Math.Max(hits[^1].End, token.EndOffset) };
            else hits.Add(new(index, token.StartOffset, token.EndOffset));
        }
        return [.. hits];
    }

    private PreviewMatch[] FindAll(CancellationToken cancellationToken)
    {
        List<PreviewMatch> hits = [];
        try
        {
            using var matcher = _query is null ? null : new PreviewMatcher(_query, cancellationToken);
            for (int index = 0; index < _blocks.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    string text = _rasterizer is null ? _blocks[index].Text : PageText(_rasterizer.ReadPage(index + 1, cancellationToken), null);
                    if (text.Length > 0) hits.AddRange(Find(index, text, matcher, cancellationToken));
                }
                catch (Exception e) when (e is not OperationCanceledException) { /* Skip a damaged page. */ }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException) { /* Source removed during scan. */ }
        return [.. hits];
    }

    private static string PageText(Page page, List<(int Start, Letter Letter)>? glyphs)
    {
        var text = new StringBuilder();
        foreach (var word in NearestNeighbourWordExtractor.Instance.GetWords(page.Letters))
        {
            if (text.Length > 0) text.Append(' ');
            foreach (var letter in word.Letters)
            {
                glyphs?.Add((text.Length, letter));
                text.Append(letter.Value);
            }
        }
        return text.ToString();
    }

    private static UglyToad.PdfPig.Core.PdfRectangle Bounds(Letter letter)
    {
        var b = letter.BoundingBox;
        if (b.Rotation == 0) return b;
        UglyToad.PdfPig.Core.PdfPoint[] points = [b.TopLeft, b.TopRight, b.BottomLeft, b.BottomRight];
        return new(points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X), points.Max(p => p.Y));
    }

    public PreviewPage Render(int index, double requestedWidth, CancellationToken cancellationToken) =>
        Render(index, requestedWidth, 0, cancellationToken);

    public PreviewPage Render(int index, double requestedWidth, double pixelsPerPoint, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var page = _rasterizer!.ReadPage(index + 1, cancellationToken);
        double scale = Math.Min(pixelsPerPoint > 0 ? pixelsPerPoint : requestedWidth / page.Width,
            Math.Sqrt(4_000_000 / (page.Width * page.Height)));
        scale = Math.Min(scale, 8192 / Math.Max(page.Width, page.Height));
        int width = Math.Clamp(checked((int)(page.Width * scale)), 1, 8192);
        int height = Math.Clamp(checked((int)(page.Height * scale)), 1, 8192);
        byte[] pixels = _rasterizer.Render(index + 1, width, height, cancellationToken);
        List<(int Start, Letter Letter)> glyphs = [];
        string text = PageText(page, glyphs);
        return Highlight(new(page.Width, page.Height, width, height, pixels, [])
        {
            Number = page.Number, Text = text, Glyphs = glyphs, Hits = Find(index, text, cancellationToken)
        }, cancellationToken);
    }

    public PreviewPage Highlight(PreviewPage page, CancellationToken cancellationToken)
    {
        var text = page.Text;
        var glyphs = page.Glyphs;
        var hits = page.Hits;
        int current = 0;
        List<PageMark> marks = [];
        int selected = FindPassage(_result);
        int cited = _citation is null ? -1 : FindPassage(_citation);

        int FindPassage(SearchResult result)
        {
            string passage = result.Text.Replace('\n', ' ');
            int start = text.IndexOf(passage, StringComparison.Ordinal);
            if (start < 0 || result.Location.Regions.IsEmpty || passage.Length == 0) return start;
            // Repeated text (for example a table label) must also agree with the indexed line.
            while (start >= 0)
            {
                var first = glyphs.FirstOrDefault(g => g.Start >= start).Letter;
                if (first is not null && result.Location.Regions.Any(r => r.PageNumber == page.Number &&
                    Bounds(first).Left < r.Right && Bounds(first).Right > r.Left &&
                    Bounds(first).Bottom < r.Top && Bounds(first).Top > r.Bottom)) return start;
                start = text.IndexOf(passage, start + 1, StringComparison.Ordinal);
            }
            return -1;
        }
        foreach (var (position, letter) in glyphs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var box = Bounds(letter);
            if (box.Width <= 0 || box.Height <= 0 || !double.IsFinite(box.Width + box.Height + box.Left + box.Top)) continue;
            while (current < hits.Length && hits[current].End <= position) current++;
            int hit = current < hits.Length && hits[current].Start <= position ? hits[current].Start : -1;
            bool fragment = Contains(_result, selected);
            bool citation = _citation is not null && Contains(_citation, cited);
            if (fragment || citation || hit >= 0)
                marks.Add(new(box.Left, page.Height - box.Top, box.Width, box.Height, fragment, citation, hit));

            bool Contains(SearchResult source, int start)
            {
                var location = source.Location;
                if (page.Number < location.PageStart || page.Number > location.PageEnd) return false;
                if (start >= 0 && location.PageStart == location.PageEnd)
                    return position >= start && position < start + source.Text.Length;
                return location.Regions.Any(region => region.PageNumber == page.Number &&
                    box.Left < region.Right && box.Right > region.Left && box.Bottom < region.Top && box.Top > region.Bottom);
            }
        }
        return page with { Marks = [.. marks] };
    }
}
