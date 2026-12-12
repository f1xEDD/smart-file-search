using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Text;

namespace SmartFileSearch.DocumentProcessing.Fragmentation;

/// <summary>Streams contiguous fragments using block, section, and sentence boundaries.</summary>
public sealed class HierarchicalFragmenter : IFragmenter
{
    /// <inheritdoc/>
    public async IAsyncEnumerable<Fragment> FragmentAsync(
        Guid documentId,
        IAsyncEnumerable<Block> blocks,
        ChunkingOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(options);
        var errors = options.Validate();
        if (errors.Count != 0)
        {
            throw new ArgumentException(string.Join(Environment.NewLine, errors), nameof(options));
        }

        var buffer = new FragmentBuffer(documentId, options.MinWords, options.TargetWords,
            options.MaxWords, options.MaxChars, options.Overlap);
        var sections = new SectionTracker();
        long expectedStart = 0;
        cancellationToken.ThrowIfCancellationRequested();
        await foreach (var block in blocks.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (block.Location.CharStart != expectedStart)
            {
                throw new InvalidOperationException(
                    $"Expected a block at offset {expectedStart}, received {block.Location.CharStart}.");
            }

            expectedStart = block.Location.CharEnd + 1;
            var previousSection = sections.Current;
            var section = sections.Read(block);
            if (!ReferenceEquals(section, previousSection) && buffer.StartSection(section, block) is { } prior)
            {
                yield return prior;
            }

            foreach (var part in SplitBlock(block, section, buffer.MaxWords, buffer.MaxChars))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (buffer.Add(part) is { } ready)
                {
                    yield return ready;
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.CloseWindow() is { } penultimate)
        {
            yield return penultimate;
        }

        if (buffer.EmitLast() is { } last)
        {
            yield return last;
        }
    }

    private static IEnumerable<Part> SplitBlock(Block block, Section section, int maxWords, int maxChars)
    {
        var text = block.Text;
        var words = text.Length <= maxChars ? CountWords(text, maxWords + 1L) : 0;
        var source = block.Location;
        var line = source.LineStart.HasValue && source.LineEnd - source.LineStart == text.AsSpan().Count('\n')
            ? source.LineStart
            : null;
        if (text.Length <= maxChars && words <= maxWords)
        {
            yield return new Part(block, section, 0, text.Length, words, true, line);
            yield break;
        }

        // Include inter-sentence whitespace in the preceding part to retain canonical offsets.
        using var sentences = SentenceSplitter.Split(text).GetEnumerator();
        var hasSentence = sentences.MoveNext();
        var start = 0;
        do
        {
            hasSentence = hasSentence && sentences.MoveNext();
            var end = hasSentence ? sentences.Current.Start.Value : text.Length;
            var span = text.AsSpan(start, end - start);
            words = span.Length <= maxChars ? CountWords(span, maxWords + 1L) : 0;
            if (span.Length <= maxChars && words <= maxWords)
            {
                yield return new Part(block, section, start, end, words, true, line);
                line = AdvanceLine(line, text.AsSpan(start, end - start));
                start = end;
                continue;
            }

            while (start < end)
            {
                var length = FittingLength(text.AsSpan(start, end - start), maxWords, maxChars, cutToken: true);
                if (length == 0)
                {
                    throw new InvalidOperationException("MaxChars is too small to fit a UTF-16 surrogate pair.");
                }

                span = text.AsSpan(start, length);
                yield return new Part(block, section, start, start + length, CountWords(span), false, line);
                line = AdvanceLine(line, text.AsSpan(start, length));
                start += length;
            }
        }
        while (hasSentence);
    }

    private static int FittingLength(ReadOnlySpan<char> text, int maxWords, int maxChars, bool cutToken)
    {
        var limit = Math.Min(text.Length, maxChars);
        if (limit > 0 && limit < text.Length && char.IsSurrogatePair(text[limit - 1], text[limit]))
        {
            limit--;
        }

        var index = 0;
        var words = 0;
        while (MoveToNextWord(text[..limit], ref index, out var wordStart))
        {
            if (words == maxWords)
            {
                return wordStart;
            }

            words++;
        }

        if (limit == 0 || limit == text.Length || char.IsWhiteSpace(text[limit]) || char.IsWhiteSpace(text[limit - 1]))
        {
            return limit;
        }

        for (var indexBeforeCut = limit - 1; indexBeforeCut >= 0; indexBeforeCut--)
        {
            if (char.IsWhiteSpace(text[indexBeforeCut]))
            {
                return indexBeforeCut + 1;
            }
        }

        return cutToken ? limit : 0;
    }

    private static int? AdvanceLine(int? line, ReadOnlySpan<char> text) =>
        line is { } value ? value + text.Count('\n') : null;

    private static int CountWords(ReadOnlySpan<char> text, long limit = int.MaxValue)
    {
        var count = 0;
        var index = 0;
        while (count < limit && MoveToNextWord(text, ref index, out _))
        {
            count++;
        }

        return count;
    }

    private static bool MoveToNextWord(ReadOnlySpan<char> text, ref int index, out int start)
    {
        while (index < text.Length)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
            {
                index++;
            }

            start = index;
            var hasWordCharacter = false;
            while (index < text.Length && !char.IsWhiteSpace(text[index]))
            {
                if (!hasWordCharacter && Rune.DecodeFromUtf16(text[index..], out var rune, out _) == System.Buffers.OperationStatus.Done)
                {
                    hasWordCharacter = Rune.IsLetterOrDigit(rune);
                    index += rune.Utf16SequenceLength;
                }
                else
                {
                    index++;
                }
            }

            if (hasWordCharacter)
            {
                return true;
            }
        }

        start = text.Length;
        return false;
    }

    private static int CommonPrefixLength(ImmutableArray<string> left, ImmutableArray<string> right)
    {
        var length = 0;
        while (length < left.Length && length < right.Length && left[length] == right[length])
        {
            length++;
        }

        return length;
    }

    private sealed record Section(SectionPath Path, int ChapterDepth, int ChapterId)
    {
        internal string Heading => Path.Headings.Length == 0 ? string.Empty : Path.Headings[^1];
    }

    private sealed class SectionTracker
    {
        private bool _seenHeading;
        private bool _seenBody;
        private (string Text, int Level)? _possibleTitle;
        private (string Text, int Level)? _title;

        internal Section? Current { get; private set; }

        internal Section Read(Block block)
        {
            var heading = block.Kind == BlockKind.Heading;
            if (block.HeadingLevel is { } level)
            {
                ReadHeading(block, level);
            }
            else
            {
                _seenBody |= !block.Text.AsSpan().Trim().IsEmpty;
                if (Current is { } current && current.Path.Headings.AsSpan().SequenceEqual(block.SectionPath.Headings.AsSpan()))
                {
                    return current;
                }
            }

            var path = heading ? new SectionPath(block.SectionPath.Headings.Add(block.Text)) : block.SectionPath;
            var depth = Math.Min(1, path.Headings.Length);
            if (path.Headings.Length >= 2 && _title is { } title && path.Headings[0] == title.Text)
            {
                depth = 2;
            }

            var sameChapter = Current is { } previous && previous.ChapterDepth == depth &&
                CommonPrefixLength(previous.Path.Headings, path.Headings) >= depth &&
                (!heading || path.Headings.Length != depth);
            var chapterId = (Current?.ChapterId ?? -1) + (sameChapter ? 0 : 1);
            Current = new Section(path, depth, chapterId);
            return Current;
        }

        private void ReadHeading(Block heading, int level)
        {
            if (!_seenHeading)
            {
                _seenHeading = true;
                if (!_seenBody && heading.SectionPath.Headings.IsEmpty)
                {
                    _possibleTitle = (heading.Text, level);
                }

                return;
            }

            if (_possibleTitle is { } candidate)
            {
                // A leading level-one title may have an introduction. At deeper levels,
                // body text identifies an ordinary chapter in a document with skipped levels.
                if ((candidate.Level == 1 || !_seenBody) && level > candidate.Level &&
                    heading.SectionPath.Headings.Length > 0 && heading.SectionPath.Headings[0] == candidate.Text)
                {
                    _title = candidate;
                }

                _possibleTitle = null;
                return;
            }

            if (_title is { } title && level <= title.Level)
            {
                _title = null;
            }
        }
    }

    private readonly record struct Part(
        Block Block, Section Section, int Start, int End, int Words, bool WholeSentences, int? SourceLineStart)
    {
        internal long StartOffset => Block.Location.CharStart + Start;
        internal long EndOffset => Block.Location.CharStart + End;
        internal ReadOnlySpan<char> Text => Block.Text.AsSpan(Start, End - Start);
        internal bool HasBody => Block.Kind != BlockKind.Heading && !Text.Trim().IsEmpty;

        internal Part WithStart(int start, bool wholeSentences) =>
            this with
            {
                Start = start,
                Words = CountWords(Block.Text.AsSpan(start, End - start)),
                WholeSentences = wholeSentences,
                SourceLineStart = AdvanceLine(SourceLineStart, Block.Text.AsSpan(Start, start - Start))
            };
    }

    private sealed class Window
    {
        internal List<Part> Parts { get; } = [];
        internal int Words { get; private set; }
        internal bool HasBody { get; private set; }
        internal Part First => Parts[0];
        internal Part Last => Parts[^1];

        internal int SpaceBefore(Part part) => Parts.Count == 0 || ReferenceEquals(Last.Block, part.Block) ? 0 : 1;

        internal bool CanAppend(Part part) => Parts.Count == 0 || part.StartOffset - Last.EndOffset == SpaceBefore(part);

        internal long Chars => Parts.Count == 0 ? 0 : Last.EndOffset - First.StartOffset;

        internal void Append(Part part)
        {
            Words += part.Words - SharedWord(part, part.End);
            Parts.Add(part);
            HasBody |= part.HasBody;
        }

        internal void Append(Window tail)
        {
            var rightEnd = ReferenceEquals(tail.First.Block, tail.Last.Block)
                ? tail.Last.End
                : tail.First.Block.Text.Length;
            Words += tail.Words - SharedWord(tail.First, rightEnd);
            Parts.AddRange(tail.Parts);
            HasBody |= tail.HasBody;
        }

        private int SharedWord(Part right, int rightEnd)
        {
            if (Parts.Count == 0 || !ReferenceEquals(Last.Block, right.Block) || right.Start == 0 || right.Start == rightEnd)
            {
                return 0;
            }

            var text = right.Block.Text;
            if (char.IsWhiteSpace(text[right.Start - 1]) || char.IsWhiteSpace(text[right.Start]))
            {
                return 0;
            }

            // When a character cut is later joined, its two pieces may be one word.
            var leftBound = ReferenceEquals(First.Block, right.Block) ? First.Start : 0;
            var leftStart = right.Start - 1;
            while (leftStart > leftBound && !char.IsWhiteSpace(text[leftStart - 1]))
            {
                leftStart--;
            }

            var end = right.Start + 1;
            while (end < rightEnd && !char.IsWhiteSpace(text[end]))
            {
                end++;
            }

            return CountWords(text.AsSpan(leftStart, right.Start - leftStart), 1) +
                CountWords(text.AsSpan(right.Start, end - right.Start), 1) == 2 ? 1 : 0;
        }
    }

    private sealed class FragmentBuffer(Guid documentId, int minWords, int targetWords, int maxWords, int maxChars, double overlap)
    {
        private readonly int _overlapLimit = (int)Math.Ceiling(2 * overlap * targetWords);
        private Window _active = new();
        private Window? _pending;
        private Window? _previous;
        private int _fragmentId;

        internal int MaxWords => maxWords;
        internal int MaxChars => maxChars;

        internal Fragment? StartSection(Section section, Block block)
        {
            if (_active.Parts.Count == 0 || AbsorbShortTail())
            {
                return null;
            }

            var previous = _active.Last.Section;
            var leadingHeadings = !_active.HasBody &&
                (block.HeadingLevel > _active.Last.Block.HeadingLevel ||
                 (previous.Path.Headings.Length < section.Path.Headings.Length &&
                  CommonPrefixLength(previous.Path.Headings, section.Path.Headings) == previous.Path.Headings.Length));
            return leadingHeadings || (_active.Words < minWords && previous.ChapterId == section.ChapterId)
                ? null
                : CloseWindow();
        }

        internal Fragment? Add(Part part)
        {
            if (Fits(part))
            {
                Fragment? ready = null;
                if (_active.HasBody && _active.Words >= targetWords && part.Words > 0)
                {
                    ready = CloseWindow();
                }

                _active.Append(part);
                return ready;
            }

            if (AbsorbShortTail())
            {
                _active.Append(part);
                return null;
            }

            if ((_active.Words < minWords || !_active.HasBody) && _active.CanAppend(part) &&
                TryFillShortWindow(part, out var remainder))
            {
                var ready = CloseWindow();
                _active.Append(remainder);
                return ready;
            }

            var closed = CloseWindow();
            _active.Append(part);
            return closed;
        }

        private bool Fits(Part part) => _active.CanAppend(part) && part.Words <= maxWords - _active.Words &&
            part.Text.Length + _active.Chars + _active.SpaceBefore(part) <= maxChars;

        private bool TryFillShortWindow(Part part, out Part remainder)
        {
            remainder = part;
            var wordBudget = maxWords - _active.Words;
            var charBudget = maxChars - (int)_active.Chars - _active.SpaceBefore(part);
            if (charBudget <= 0)
            {
                return false;
            }

            var length = 0;
            var atSentenceBoundary = false;
            if (part.Block.Kind == BlockKind.Heading)
            {
                return false;
            }

            if (part.WholeSentences)
            {
                // Use the largest prefix of whole sentences that fits before cutting inside a sentence.
                var text = part.Start == 0 && part.End == part.Block.Text.Length ? part.Block.Text : part.Text.ToString();
                var prefixWords = 0;
                foreach (var sentence in SentenceSplitter.Split(text).Skip(1))
                {
                    var end = sentence.Start.Value;
                    if (end > charBudget)
                    {
                        break;
                    }

                    prefixWords += CountWords(text.AsSpan(length, end - length), wordBudget - prefixWords + 1L);
                    if (prefixWords > wordBudget)
                    {
                        break;
                    }

                    length = end;
                }

                atSentenceBoundary = length > 0;
            }

            if (length == 0)
            {
                length = FittingLength(part.Text, wordBudget, charBudget, cutToken: !_active.HasBody);
            }

            if (length == 0)
            {
                return false;
            }

            var prefix = part with
            {
                End = part.Start + length,
                Words = CountWords(part.Text[..length]),
                WholeSentences = atSentenceBoundary
            };
            if (!_active.HasBody && !prefix.HasBody)
            {
                return false;
            }

            _active.Append(prefix);
            remainder = part.WithStart(prefix.End, atSentenceBoundary);
            return true;
        }

        private bool AbsorbShortTail()
        {
            if (_pending is not { } pending || !_active.HasBody || _active.Words >= minWords ||
                !ReferenceEquals(pending.Last.Section, _active.First.Section) ||
                !pending.CanAppend(_active.First) || pending.Words + (long)_active.Words > maxWords ||
                _active.Last.EndOffset - pending.First.StartOffset > maxChars)
            {
                return false;
            }

            pending.Append(_active);
            _active = new Window();
            return true;
        }

        internal Fragment? CloseWindow()
        {
            if (AbsorbShortTail())
            {
                return null;
            }

            if (!_active.HasBody)
            {
                _active = new Window();
                return null;
            }

            var ready = _pending is { } pending ? Emit(pending, hasNext: true) : null;
            _pending = _active;
            _active = new Window();
            return ready;
        }

        internal Fragment? EmitLast() => _pending is { } pending ? Emit(pending, hasNext: false) : null;

        private Fragment Emit(Window window, bool hasNext)
        {
            var suffix = FindOverlap(window);
            List<Part> parts = suffix.Count == 0 ? window.Parts : [.. suffix, .. window.Parts];
            var words = window.Words + suffix.Sum(part => part.Words);
            var fragment = CreateFragment(documentId, _fragmentId++, parts, words, hasNext);
            _previous = window;
            return fragment;
        }

        private List<Part> FindOverlap(Window next)
        {
            if (_previous is not { } previous || _overlapLimit == 0 || !previous.CanAppend(next.First) ||
                !ReferenceEquals(previous.Last.Section, next.First.Section))
            {
                return [];
            }

            var availableWords = Math.Min(_overlapLimit, Math.Min(next.Words, maxWords - next.Words));
            if (2L * next.Words < minWords)
            {
                availableWords = Math.Min(availableWords, next.Words - 1);
            }

            if (availableWords <= 0)
            {
                return [];
            }

            var goal = previous.Words * overlap;
            var keptWords = 0;
            var keptIndex = previous.Parts.Count;
            var keptStart = 0;
            for (var index = previous.Parts.Count - 1; index >= 0; index--)
            {
                var part = previous.Parts[index];
                if (!ReferenceEquals(part.Section, next.First.Section) || !part.WholeSentences ||
                    part.Block.Kind == BlockKind.Heading)
                {
                    break;
                }

                var text = part.Start == 0 && part.End == part.Block.Text.Length ? part.Block.Text : part.Text.ToString();
                var sentences = SentenceSplitter.Split(text).ToArray();
                for (var sentenceIndex = sentences.Length - 1; sentenceIndex >= 0; sentenceIndex--)
                {
                    var sentence = sentences[sentenceIndex];
                    var start = part.Start + sentence.Start.Value;
                    var words = CountWords(text.AsSpan(sentence));
                    var candidate = keptWords + (long)words;
                    if (candidate >= previous.Words || candidate > availableWords ||
                        next.Last.EndOffset - (part.Block.Location.CharStart + start) > maxChars ||
                        (keptWords > 0 && Math.Abs(candidate - goal) >= Math.Abs(keptWords - goal)))
                    {
                        return TrimToOverlap(previous, keptIndex, keptStart, keptWords);
                    }

                    keptWords = (int)candidate;
                    keptIndex = index;
                    keptStart = start;
                }
            }

            return TrimToOverlap(previous, keptIndex, keptStart, keptWords);
        }

        private static List<Part> TrimToOverlap(Window window, int index, int start, int words)
        {
            if (words == 0)
            {
                return [];
            }

            var suffix = window.Parts.GetRange(index, window.Parts.Count - index);
            suffix[0] = suffix[0].WithStart(start, wholeSentences: true);
            return suffix;
        }
    }

    private static Fragment CreateFragment(Guid documentId, int fragmentId, List<Part> parts, int words, bool hasNext)
    {
        var first = parts[0];
        var last = parts[^1];
        var text = new StringBuilder((int)(last.EndOffset - first.StartOffset));
        var regions = ImmutableArray.CreateBuilder<PdfRegion>();
        int? pageStart = null;
        int? pageEnd = null;
        int? lineStart = null;
        int? lineEnd = null;
        Block? previousBlock = null;
        var section = first.Section;
        var path = section.Path;
        var prefixLength = path.Headings.Length;
        var leadingHeadings = true;
        var headingTexts = new List<string>();
        var seenHeadings = new HashSet<string>(StringComparer.Ordinal);

        foreach (var part in parts)
        {
            var block = part.Block;
            var source = block.Location;
            if (!ReferenceEquals(block, previousBlock))
            {
                if (previousBlock is not null)
                {
                    text.Append('\n');
                }

                pageStart = MinPresent(pageStart, source.PageStart);
                pageEnd = MaxPresent(pageEnd, source.PageEnd);
                regions.AddRange(source.Regions);
            }

            lineStart = MinPresent(lineStart, part.SourceLineStart ?? source.LineStart);
            var partLineEnd = part.End == block.Text.Length
                ? source.LineEnd
                : AdvanceLine(part.SourceLineStart, part.Text.EndsWith("\n") ? part.Text[..^1] : part.Text);
            lineEnd = MaxPresent(lineEnd, partLineEnd ?? source.LineEnd);
            text.Append(part.Text);

            if (!ReferenceEquals(section, part.Section))
            {
                // A leading title belongs to the first chapter it introduces.
                var commonLength = CommonPrefixLength(path.Headings, part.Section.Path.Headings);
                var detachedLeadingHeading = leadingHeadings && block.HeadingLevel > previousBlock?.HeadingLevel &&
                    commonLength < path.Headings.Length;
                if (detachedLeadingHeading ||
                    (section.ChapterId != part.Section.ChapterId && commonLength == path.Headings.Length))
                {
                    path = part.Section.Path;
                    prefixLength = path.Headings.Length;
                }
                else
                {
                    prefixLength = Math.Min(prefixLength, commonLength);
                }

                section = part.Section;
            }

            if (section.Heading.Length > 0 && seenHeadings.Add(section.Heading))
            {
                headingTexts.Add(section.Heading);
            }

            leadingHeadings &= block.Kind == BlockKind.Heading;
            previousBlock = block;
        }

        var location = new SourceLocation(first.StartOffset, last.EndOffset, pageStart, pageEnd, lineStart, lineEnd,
            first.Block.Location.ParagraphIndex, regions.ToImmutable());
        var sectionPath = prefixLength == path.Headings.Length ? path : new SectionPath(path.Headings[..prefixLength]);
        return new Fragment(fragmentId, documentId, text.ToString(), sectionPath, string.Join('\n', headingTexts),
            location, fragmentId == 0 ? null : fragmentId - 1, hasNext ? fragmentId + 1 : null, words);
    }

    private static int? MinPresent(int? current, int? value) =>
        current is null ? value : value is null ? current : Math.Min(current.Value, value.Value);

    private static int? MaxPresent(int? current, int? value) =>
        current is null ? value : value is null ? current : Math.Max(current.Value, value.Value);
}
