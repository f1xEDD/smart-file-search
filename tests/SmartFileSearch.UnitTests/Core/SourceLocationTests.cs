using AwesomeAssertions;
using SmartFileSearch.Core.Extraction;
using Xunit;

namespace SmartFileSearch.UnitTests.Core;

public sealed class SourceLocationTests
{
    [Fact]
    public void Create_CharacterOnlyRange_PreservesZeroBasedOffsets()
    {
        var location = new SourceLocation(0, 0);

        location.CharStart.Should().Be(0);
        location.CharEnd.Should().Be(0);
        location.PageStart.Should().BeNull();
        location.PageEnd.Should().BeNull();
        location.LineStart.Should().BeNull();
        location.LineEnd.Should().BeNull();
        location.ParagraphIndex.Should().BeNull();
        location.Regions.Should().BeEmpty();
    }

    [Fact]
    public void Create_PdfLocation_PreservesPageAndRegionOrder()
    {
        var first = new PdfRegion(2, 11, 25, 100, 40);
        var second = new PdfRegion(3, 14, 20, 102, 34);

        var location = new SourceLocation(30, 96, pageStart: 2, pageEnd: 3, regions: [first, second]);

        location.CharStart.Should().Be(30);
        location.CharEnd.Should().Be(96);
        location.PageStart.Should().Be(2);
        location.PageEnd.Should().Be(3);
        location.Regions.Should().Equal(first, second);
    }

    [Fact]
    public void Create_TextLocation_PreservesOneBasedLinesAndZeroBasedParagraph()
    {
        var location = new SourceLocation(5, 20, lineStart: 1, lineEnd: 2, paragraphIndex: 0);

        location.LineStart.Should().Be(1);
        location.LineEnd.Should().Be(2);
        location.ParagraphIndex.Should().Be(0);
    }

    [Theory]
    [InlineData(2, null, null, null, "pageEnd")]
    [InlineData(null, 2, null, null, "pageStart")]
    [InlineData(null, null, 2, null, "lineEnd")]
    [InlineData(null, null, null, 2, "lineStart")]
    public void Create_WithOnlyOneSpanEndpoint_RejectsSpan(int? pageStart, int? pageEnd, int? lineStart, int? lineEnd, string parameter)
    {
        Action create = () => _ = new SourceLocation(0, 1, pageStart, pageEnd, lineStart, lineEnd);

        create.Should().ThrowExactly<ArgumentException>().WithParameterName(parameter);
    }

    [Fact]
    public void With_SourceCoordinatesChange_PreservesSpanInvariants()
    {
        var location = new SourceLocation(0, 10, 1, 2, 1, 3, regions: [new PdfRegion(1, 0, 0, 1, 1)]);

        SourceLocation updated = location with { CharStart = 2, CharEnd = 9, PageEnd = 1, LineStart = 3, Regions = default };
        Action changeStart = () => _ = location with { CharStart = -1 };
        Action changeEnd = () => _ = location with { CharEnd = -1 };
        Action removePageEnd = () => _ = location with { PageEnd = null };
        Action removeLineStart = () => _ = location with { LineStart = null };
        Action changeParagraph = () => _ = location with { ParagraphIndex = -1 };

        updated.Should().Be(new SourceLocation(2, 9, 1, 1, 3, 3));
        changeStart.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(SourceLocation.CharStart));
        changeEnd.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(SourceLocation.CharEnd));
        removePageEnd.Should().ThrowExactly<ArgumentException>().WithParameterName(nameof(SourceLocation.PageEnd));
        removeLineStart.Should().ThrowExactly<ArgumentException>().WithParameterName(nameof(SourceLocation.LineStart));
        changeParagraph.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(SourceLocation.ParagraphIndex));
    }

    [Theory]
    [InlineData(-1, 1, null, null, null, null, null, "charStart")]
    [InlineData(10, 9, null, null, null, null, null, "charEnd")]
    [InlineData(0, 1, 0, null, null, null, null, "pageStart")]
    [InlineData(0, 1, null, 0, null, null, null, "pageEnd")]
    [InlineData(0, 1, 3, 2, null, null, null, "pageEnd")]
    [InlineData(0, 1, null, null, 0, null, null, "lineStart")]
    [InlineData(0, 1, null, null, null, 0, null, "lineEnd")]
    [InlineData(0, 1, null, null, 3, 2, null, "lineEnd")]
    [InlineData(0, 1, null, null, null, null, -1, "paragraphIndex")]
    public void Create_InvalidRange_IdentifiesInvalidCoordinate(
        long charStart, long charEnd, int? pageStart, int? pageEnd, int? lineStart, int? lineEnd,
        int? paragraphIndex, string parameterName)
    {
        Action create = () => _ = new SourceLocation(charStart, charEnd, pageStart, pageEnd, lineStart, lineEnd, paragraphIndex);

        create.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(parameterName);
    }
}
