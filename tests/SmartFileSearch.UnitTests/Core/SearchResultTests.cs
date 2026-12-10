using System.Collections.Immutable;
using AwesomeAssertions;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using Xunit;

namespace SmartFileSearch.UnitTests.Core;

public sealed class SearchResultTests
{
    private const string Text = "A😀 BC";

    [Fact]
    [Trait("AC", "AC-09")]
    public void Create_ValidRanges_UsesUtf16SubstringsAndAllowsAdjacentHighlights()
    {
        var snippet = new TextRange(1, 6);
        TextRange[] highlights = [new(0, 1), new(1, 3), new(4, 6)];

        SearchResult result = Create(snippet, [.. highlights]);

        result.Text[result.SnippetRange.Start..result.SnippetRange.End].Should().Be("😀 BC");
        result.Highlights.Select(range => result.Text[range.Start..range.End]).Should().Equal("A", "😀", "BC");
    }

    [Fact]
    public void Create_SnippetEndExceedsText_RejectsRange()
    {
        Action create = () => _ = Create(new TextRange(0, Text.Length + 1), []);

        create.Should().ThrowExactly<ArgumentException>().WithParameterName(nameof(SearchResult.SnippetRange));
    }

    [Theory]
    [InlineData(4, 6, 0, 1)]
    [InlineData(0, 3, 1, 4)]
    [InlineData(0, 1, 1, 7)]
    public void Create_UnsortedOverlappingOrOutOfBoundsHighlights_RejectsRanges(
        int firstStart, int firstEnd, int secondStart, int secondEnd)
    {
        Action create = () => _ = Create(new TextRange(0, 1), [new(firstStart, firstEnd), new(secondStart, secondEnd)]);

        create.Should().ThrowExactly<ArgumentException>().WithParameterName(nameof(SearchResult.Highlights));
    }

    [Fact]
    public void With_ResultRangesOrTextChange_RevalidatesAllRanges()
    {
        SearchResult result = Create(new TextRange(1, 3), [new(1, 3), new(4, 6)]);

        SearchResult changed = result with { SnippetRange = new TextRange(0, 1), Highlights = default, Text = "A" };
        Action changeSnippet = () => _ = result with { SnippetRange = new TextRange(1, 7) };
        Action changeHighlights = () => _ = result with { Highlights = [new(1, 4), new(3, 5)] };
        Action dropSnippetText = () => _ = (result with { Highlights = [] }) with { Text = "A" };
        Action dropHighlightText = () => _ = result with { Text = "A😀" };

        changed.Text.Should().Be("A");
        changed.SnippetRange.Should().Be(new TextRange(0, 1));
        changed.Highlights.IsDefault.Should().BeFalse();
        changed.Highlights.Should().BeEmpty();
        changeSnippet.Should().ThrowExactly<ArgumentException>().WithParameterName(nameof(SearchResult.SnippetRange));
        changeHighlights.Should().ThrowExactly<ArgumentException>().WithParameterName(nameof(SearchResult.Highlights));
        dropSnippetText.Should().ThrowExactly<ArgumentException>().WithParameterName(nameof(SearchResult.Text));
        dropHighlightText.Should().ThrowExactly<ArgumentException>().WithParameterName(nameof(SearchResult.Text));
    }

    [Fact]
    public void Create_DefaultArrays_NormalizesFragmentIdsAndHighlights()
    {
        SearchResult result = Create(new TextRange(Text.Length, Text.Length), default);

        result.SnippetRange.End.Should().Be(Text.Length);
        result.FragmentIds.IsDefault.Should().BeFalse();
        result.FragmentIds.Should().BeEmpty();
        result.Highlights.IsDefault.Should().BeFalse();
        result.Highlights.Should().BeEmpty();
    }

    private static SearchResult Create(TextRange snippet, ImmutableArray<TextRange> highlights) =>
        new(default, Text, snippet, highlights, new SourceLocation(10, 10 + Text.Length), new SectionPath([]),
            0.5, RelevanceTier.Medium, new MatchExplanation([], 0, 0, 0, 0, 0, 0, false, 0));
}
