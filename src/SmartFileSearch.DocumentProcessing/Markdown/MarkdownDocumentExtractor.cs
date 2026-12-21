using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.Yaml;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Parsers.Inlines;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.DocumentProcessing.FormatDetection;
using SmartFileSearch.DocumentProcessing.Text;
using MarkdownBlock = Markdig.Syntax.Block;
using ExtractedBlock = SmartFileSearch.Core.Extraction.Block;

namespace SmartFileSearch.DocumentProcessing.Markdown;

public sealed partial class MarkdownDocumentExtractor : IDocumentExtractor
{
    internal Action<string, BlockKind, int?, PreviewStyle?>? Preview { get; init; }

    private static readonly MarkdownPipeline Pipeline = CreatePipeline();

    public DocumentFormat Format => DocumentFormat.Markdown;

    public bool CanHandle(string path, ReadOnlySpan<byte> header) =>
        DocumentFormatDetector.IsTextCandidate(path, header, Format);

    public async Task<ExtractedDocument> ExtractAsync(string path, IProgress<IndexingProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var reader = await TextSource.OpenAsync(path, progress, cancellationToken).ConfigureAwait(false);
        var source = new StringBuilder();
        char[] input = new char[16 * 1024];
        TextSource.ControlRun controlRun = default;
        int count;
        do
        {
            (count, controlRun) = await TextSource.ReadAsync(reader, input, path, controlRun, cancellationToken)
                .ConfigureAwait(false);
            int textCount = count;
            if (controlRun.Padding >= TextSource.BinaryControlRunLength)
            {
                // This run either ends the document or makes the next read fail.
                while (textCount > 0 && input[textCount - 1] is '\0' or '\u001A')
                {
                    textCount--;
                }
            }
            source.Append(input, 0, textCount);
        } while (count != 0);

        while (source.Length > 0 && source[^1] is '\0' or '\u001A')
        {
            source.Length--;
        }

        progress?.Report(new IndexingProgress(IndexingStage.Extracting, reader.BaseStream.Length, reader.BaseStream.Length));
        string markdown = source.ToString();
        return new ExtractedDocument(new DocumentMetadata(), token => ReadBlocksAsync(markdown, path, token));
    }

    private async IAsyncEnumerable<ExtractedBlock> ReadBlocksAsync(string source, string path,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Markdig replaces NUL with U+FFFD during parsing; remove it while it is still a control character.
        source = source.Replace("\0", "", StringComparison.Ordinal)
            .Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var document = Markdig.Markdown.Parse(source, Pipeline);
        var lineStarts = new List<int> { 0 };
        for (int i = 0; i < source.Length; i++)
        {
            if (source[i] == '\n') lineStarts.Add(i + 1);
        }

        var blocks = new CanonicalBlocks();
        bool emitted = false;
        await Task.CompletedTask.ConfigureAwait(false);
        foreach (var block in Visit(document, false, cancellationToken))
        {
            string value = CanonicalBlocks.Normalize(block.Text);
            PreviewStyle? style = Preview is not null && block.Cells is { } cells
                ? new([], CellLengths: [.. cells.Select(cell => CanonicalBlocks.Normalize(cell).Length)]) : null;
            if (Preview is not null && block.Source is LeafBlock { Inline: { } inline })
            {
                List<PreviewRun> runs = [];
                List<string> images = [];
                InlineText(inline, runs, images);
                string? marker = block.Source.Parent is ListItemBlock item
                    ? item.Parent is ListBlock { IsOrdered: true } ? $"{item.Order}." : "•" : null;
                style = new([.. runs], Images: [.. images], Marker: marker);
            }
            if (string.IsNullOrWhiteSpace(value))
            {
                if (style is { Images.Length: > 0 }) Preview?.Invoke("", block.Kind, null, style);
                continue;
            }

            emitted = true;
            var (start, end) = block.Source is CodeBlock code && code.Lines.Count > 0
                ? (code.Lines.Lines[0].Line + 1, code.Lines.Lines[code.Lines.Count - 1].Line + 1)
                : (LineAt(block.Source.Span.Start), LineAt(block.Source.Span.End));
            if (block.Source is HtmlBlock)
            {
                var withoutLeading = value.AsSpan().TrimStart('\n');
                var trimmed = withoutLeading.TrimEnd('\n');
                start += value.Length - withoutLeading.Length;
                end -= withoutLeading.Length - trimmed.Length;
                value = trimmed.ToString();
            }

            Preview?.Invoke(value, block.Kind, block.Level, style);
            yield return blocks.Add(block.Kind, value, start, end,
                headingLevel: block.Level);
        }

        if (!emitted)
        {
            throw TextSource.Empty(path);
        }

        int LineAt(int offset)
        {
            int index = lineStarts.BinarySearch(offset);
            return index >= 0 ? index + 1 : ~index;
        }
    }

    private static IEnumerable<RenderedBlock> Visit(MarkdownBlock block, bool inList, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (block)
        {
            case HeadingBlock heading:
                yield return new(BlockKind.Heading, InlineText(heading.Inline), heading, heading.Level);
                break;
            case ParagraphBlock paragraph:
                yield return new(inList ? BlockKind.ListItem : BlockKind.Paragraph, InlineText(paragraph.Inline), paragraph);
                break;
            case YamlFrontMatterBlock:
                break;
            case CodeBlock code:
                yield return new(BlockKind.CodeBlock, code.Lines.ToString(), code);
                break;
            case HtmlBlock html:
                yield return new(BlockKind.Paragraph, HtmlText(html), html);
                break;
            case Table table:
                foreach (TableRow row in table.OfType<TableRow>())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var cells = row.OfType<TableCell>().Select(cell =>
                        string.Join(' ', cell.OfType<LeafBlock>().Select(leaf => InlineText(leaf.Inline)))).ToArray();
                    yield return new(BlockKind.TableRow, string.Join(" | ", cells), row, Cells: cells);
                }
                break;
            case ContainerBlock container:
                foreach (var child in container)
                {
                    foreach (var rendered in Visit(child, inList || block is ListItemBlock, cancellationToken))
                    {
                        yield return rendered;
                    }
                }
                break;
        }
    }

    private static string HtmlText(HtmlBlock html)
    {
        string value = HtmlMarkup().Replace(html.Lines.ToString(),
            match => new string('\n', match.ValueSpan.Count('\n')));
        if (!value.Contains('&')) return value;

        // Only physical line breaks advance the source line. Encoded line breaks
        // inside a line are whitespace, and those at its edges can be omitted.
        var text = new StringBuilder(value.Length);
        foreach (var range in value.AsSpan().Split('\n'))
        {
            if (range.Start.Value > 0) text.Append('\n');
            string decoded = WebUtility.HtmlDecode(value[range]);
            text.Append(decoded.Trim('\r', '\n').Replace("\r\n", " ", StringComparison.Ordinal)
                .Replace('\r', ' ').Replace('\n', ' '));
        }

        return text.ToString();
    }

    private static string InlineText(ContainerInline? inline, List<PreviewRun>? runs = null, List<string>? images = null)
    {
        var text = new StringBuilder();
        Append(inline);
        return text.ToString().TrimEnd(' ', '\t', '\n');

        void Append(Inline? item)
        {
            int start = text.Length;
            switch (item)
            {
                case LiteralInline literal:
                    var value = literal.Content.AsSpan();
                    text.Append(text.Length == 0 || text[^1] == '\n' ? value.TrimStart() : value);
                    break;
                case CodeInline code:
                    text.Append(code.Content);
                    runs?.Add(new(start, text.Length, Code: true));
                    break;
                case AutolinkInline link:
                    text.Append(link.Url);
                    break;
                case HtmlEntityInline entity:
                    text.Append(entity.Transcoded.AsSpan());
                    break;
                case LineBreakInline:
                    while (text.Length > 0 && text[^1] is ' ' or '\t') text.Length--;
                    text.Append('\n');
                    break;
                case HtmlInline html:
                    text.Append('\n', html.Tag.AsSpan().Count('\n'));
                    break;
                case ContainerInline container:
                    foreach (var child in container) Append(child);
                    if (container is EmphasisInline emphasis)
                        runs?.Add(new(start, text.Length, emphasis.DelimiterCount >= 2, emphasis.DelimiterCount % 2 == 1));
                    if (container is LinkInline { IsImage: true, Url: { } url }) images?.Add(url);
                    else if (container is LinkInline) runs?.Add(new(start, text.Length, Underline: true));
                    break;
            }
        }
    }

    private static MarkdownPipeline CreatePipeline()
    {
        var builder = new MarkdownPipelineBuilder().UsePipeTables().UseYamlFrontMatter();
        builder.InlineParsers.Replace<CodeInlineParser>(new SourceLineCodeParser());
        return builder.Build();
    }

    private sealed class SourceLineCodeParser : CodeInlineParser
    {
        public override bool Match(InlineProcessor processor, ref StringSlice slice)
        {
            int start = slice.Start;
            if (!base.Match(processor, ref slice)) return false;
            if (processor.Inline is CodeInline code)
            {
                int delimiters = code.DelimiterCount;
                // The inline source slice has already had its quote/list container markers removed.
                var source = slice.Text.AsSpan(start + delimiters, slice.Start - start - 2 * delimiters);
                if (source.Contains('\n'))
                {
                    if (source.Length == code.ContentSpan.Length + 2)
                    {
                        // Keep Markdig's one-space trim, but retain the original source line breaks.
                        if (source[0] == ' ') source = source[1..];
                        if (source[^1] == ' ') source = source[..^1];
                    }

                    code.Content = source.ToString();
                }
            }

            return true;
        }
    }

    [GeneratedRegex("""<!--[\s\S]*?-->|</?[A-Za-z](?:[^<>"']|"[^"]*"|'[^']*')*>|<![^>]*>|<\?[^>]*\?>""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex HtmlMarkup();

    private sealed record RenderedBlock(BlockKind Kind, string Text, MarkdownBlock Source, int? Level = null, string[]? Cells = null);
}
