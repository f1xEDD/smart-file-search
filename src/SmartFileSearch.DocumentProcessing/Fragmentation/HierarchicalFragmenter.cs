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

        var minWords = options.MinWords;
        var targetWords = options.TargetWords;
        var maxWords = options.MaxWords;
        var overlap = options.Overlap;
        var window = new List<Part>();
        var wordCount = 0;
        var fragmentId = 0;
        var overlapPartCount = 0;
        var overlapWords = 0;
        Section? section = null;
        var hasChapter = false;

        cancellationToken.ThrowIfCancellationRequested();
        await foreach (var block in blocks.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isHeading = block.Kind == BlockKind.Heading;
            var startsChapter = block.HeadingLevel == 1;
            var canMergeTail = hasChapter && !startsChapter;

            if (isHeading || section is null)
            {
                section = new Section(isHeading ? block.Text : block.SectionPath.Headings.LastOrDefault() ?? string.Empty);
                hasChapter |= startsChapter;
            }

            foreach (var part in SplitBlock(block, section, maxWords))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sameSection = window.Count > 0 && ReferenceEquals(window[^1].Section, section);
                var sectionBoundary = window.Count > 0 && !sameSection && (!canMergeTail || wordCount >= minWords);
                var exceedsMax = part.Words > maxWords - wordCount;
                if (!sectionBoundary && exceedsMax && wordCount < minWords && overlapPartCount > 0 &&
                    part.Words <= maxWords - (wordCount - overlapWords))
                {
                    // Prefer filling a short fragment with new text when its overlap would prevent that.
                    window.RemoveRange(0, overlapPartCount);
                    wordCount -= overlapWords;
                    overlapPartCount = 0;
                    overlapWords = 0;
                    exceedsMax = false;
                }

                if (sectionBoundary || exceedsMax || (sameSection && wordCount >= targetWords && part.Words > 0))
                {
                    // The incoming part guarantees an ordinal neighbor, even if the source pauses here.
                    var ready = CreateFragment(documentId, fragmentId++, window, wordCount, hasNext: true);
                    overlapWords = sameSection ? KeepOverlap(window, wordCount, overlap, maxWords - part.Words) : 0;
                    if (!sameSection)
                    {
                        window.Clear();
                    }

                    overlapPartCount = window.Count;
                    wordCount = overlapWords;
                    yield return ready;
                }

                window.Add(part);
                wordCount += part.Words;
            }
        }

        if (window.Count > 0)
        {
            yield return CreateFragment(documentId, fragmentId, window, wordCount, hasNext: false);
        }
    }

    private static IEnumerable<Part> SplitBlock(Block block, Section section, int maxWords)
    {
        var words = CountWords(block.Text.AsSpan(), maxWords + 1L);
        if (words <= maxWords)
        {
            yield return new Part(block, section, 0, block.Text.Length, words, SentenceCut.Whole);
            yield break;
        }

        // Carry inter-sentence whitespace in the preceding part so consecutive parts are contiguous.
        using var sentences = SentenceSplitter.Split(block.Text).GetEnumerator();
        if (!sentences.MoveNext())
        {
            yield break;
        }

        var start = 0;
        bool hasNext;
        do
        {
            hasNext = sentences.MoveNext();
            var end = hasNext ? sentences.Current.Start.Value : block.Text.Length;
            words = CountWords(block.Text.AsSpan(start, end - start));
            if (words <= maxWords)
            {
                yield return new Part(block, section, start, end, words, SentenceCut.Whole);
            }
            else
            {
                foreach (var part in SplitLongSentence(block, section, start, end, maxWords))
                {
                    yield return part;
                }
            }

            start = end;
        }
        while (hasNext);
    }

    private static IEnumerable<Part> SplitLongSentence(Block block, Section section, int start, int end, int maxWords)
    {
        var words = 0;
        var index = start;
        while (MoveToNextWord(block.Text.AsSpan(0, end), ref index, out var wordStart))
        {
            if (words == maxWords)
            {
                yield return new Part(block, section, start, wordStart, words, SentenceCut.Partial);
                start = wordStart;
                words = 0;
            }

            words++;
        }

        yield return new Part(block, section, start, end, words, SentenceCut.Partial);
    }

    private static int KeepOverlap(List<Part> window, int wordCount, double overlap, int availableWords)
    {
        if (overlap == 0 || availableWords == 0)
        {
            window.Clear();
            return 0;
        }

        var goal = wordCount * overlap;
        var section = window[^1].Section;
        var keptWords = 0;
        var keptIndex = window.Count;
        var keptStart = 0;
        for (var index = window.Count - 1; index >= 0; index--)
        {
            var part = window[index];
            if (!ReferenceEquals(part.Section, section) || part.Cut == SentenceCut.Partial)
            {
                break;
            }

            var text = part.Block.Text[part.Start..part.End];
            var sentences = SentenceSplitter.Split(text).ToArray();
            for (var sentenceIndex = sentences.Length - 1; sentenceIndex >= 0; sentenceIndex--)
            {
                var sentence = sentences[sentenceIndex];
                var words = CountWords(text.AsSpan(sentence));
                var candidate = keptWords + words;
                // Keep a proper suffix and choose the closest word count among contiguous whole sentences.
                if (candidate >= wordCount || candidate > availableWords ||
                    (keptWords > 0 && Math.Abs(candidate - goal) >= Math.Abs(keptWords - goal)))
                {
                    return TrimToOverlap(window, keptIndex, keptStart, keptWords);
                }

                keptWords = candidate;
                keptIndex = index;
                keptStart = part.Start + sentence.Start.Value;
            }
        }

        return TrimToOverlap(window, keptIndex, keptStart, keptWords);
    }

    private static int TrimToOverlap(List<Part> window, int index, int start, int words)
    {
        if (words == 0)
        {
            window.Clear();
            return 0;
        }

        window.RemoveRange(0, index);
        window[0] = window[0] with { Start = start };
        return words;
    }

    private static Fragment CreateFragment(Guid documentId, int fragmentId, List<Part> window, int wordCount, bool hasNext)
    {
        var first = window[0];
        var last = window[^1];
        var text = new StringBuilder();
        var regions = ImmutableArray.CreateBuilder<PdfRegion>();
        int? pageStart = null;
        int? pageEnd = null;
        int? lineStart = null;
        int? lineEnd = null;
        Block? previous = null;

        foreach (var part in window)
        {
            var block = part.Block;
            if (!ReferenceEquals(block, previous))
            {
                if (previous is not null)
                {
                    text.Append('\n');
                }

                var source = block.Location;
                pageStart = MinPresent(pageStart, source.PageStart);
                pageEnd = MaxPresent(pageEnd, source.PageEnd);
                lineStart = MinPresent(lineStart, source.LineStart);
                lineEnd = MaxPresent(lineEnd, source.LineEnd);
                regions.AddRange(source.Regions);
                previous = block;
            }

            text.Append(block.Text, part.Start, part.End - part.Start);
        }

        var location = new SourceLocation(first.Block.Location.CharStart + first.Start,
            last.Block.Location.CharStart + last.End, pageStart, pageEnd, lineStart, lineEnd,
            first.Block.Location.ParagraphIndex, regions.ToImmutable());
        return new Fragment(fragmentId, documentId, text.ToString(), first.Block.SectionPath, first.Section.Heading,
            location, fragmentId == 0 ? null : fragmentId - 1, hasNext ? fragmentId + 1 : null, wordCount);
    }

    private static int? MinPresent(int? current, int? value) =>
        current is null ? value : value is null ? current : Math.Min(current.Value, value.Value);

    private static int? MaxPresent(int? current, int? value) =>
        current is null ? value : value is null ? current : Math.Max(current.Value, value.Value);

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

    private sealed record Section(string Heading);

    private readonly record struct Part(Block Block, Section Section, int Start, int End, int Words, SentenceCut Cut);

    private enum SentenceCut { Whole, Partial }
}

