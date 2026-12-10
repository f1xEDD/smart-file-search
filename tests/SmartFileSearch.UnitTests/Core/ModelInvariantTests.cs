using AwesomeAssertions;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using Xunit;

namespace SmartFileSearch.UnitTests.Core;

public sealed class ModelInvariantTests
{
    [Theory]
    [InlineData(BlockKind.Heading, 2)]
    [InlineData(BlockKind.Paragraph, null)]
    public void Create_MatchingBlockKindAndLevel_PreservesLevel(BlockKind kind, int? headingLevel)
    {
        var block = new Block(kind, "Title", new SourceLocation(0, 5), new SectionPath([]), headingLevel);

        block.Kind.Should().Be(kind);
        block.HeadingLevel.Should().Be(headingLevel);
    }

    [Theory]
    [InlineData(BlockKind.Heading, null)]
    [InlineData(BlockKind.Heading, 0)]
    [InlineData(BlockKind.Paragraph, 1)]
    public void Create_MismatchedBlockKindAndLevel_RejectsLevel(BlockKind kind, int? headingLevel)
    {
        Action create = () => _ = new Block(kind, "Text", new SourceLocation(0, 4), new SectionPath([]), headingLevel);

        create.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(headingLevel));
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public void Create_BlockAfterLineSeparator_UsesHalfOpenUtf16Offsets()
    {
        var first = new Block(BlockKind.Paragraph, "😀", new SourceLocation(0, 2), new SectionPath([]));
        var second = new Block(BlockKind.Paragraph, "Title", new SourceLocation(first.Location.CharEnd + 1, 8), new SectionPath([]));
        string canonicalText = first.Text + "\n" + second.Text;

        canonicalText[(int)first.Location.CharStart..(int)first.Location.CharEnd].Should().Be(first.Text);
        canonicalText[(int)second.Location.CharStart..(int)second.Location.CharEnd].Should().Be(second.Text);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void Create_BlockRangeLengthDiffersFromUtf16TextLength_RejectsRange(int length)
    {
        var location = new SourceLocation(12, 12 + length);
        Action create = () => _ = new Block(BlockKind.Paragraph, "😀", location, new SectionPath([]));

        create.Should().ThrowExactly<ArgumentException>().WithParameterName(nameof(location));
    }

    [Fact]
    public void With_BlockTextOrLocationChanges_EnforcesMatchingLength()
    {
        var block = new Block(BlockKind.Heading, "A😀", new SourceLocation(0, 3), new SectionPath([]), 2);

        Block changed = block with { Text = "abc", Location = new SourceLocation(10, 13), HeadingLevel = 1 };
        Action changeText = () => _ = block with { Text = "a" };
        Action changeLocation = () => _ = block with { Location = new SourceLocation(0, 2) };
        Action changeKind = () => _ = block with { Kind = BlockKind.Paragraph };
        Action changeLevel = () => _ = block with { HeadingLevel = null };

        changed.Text.Should().Be("abc");
        changed.Location.CharStart.Should().Be(10);
        changed.HeadingLevel.Should().Be(1);
        changeText.Should().ThrowExactly<ArgumentException>().WithParameterName(nameof(Block.Text));
        changeLocation.Should().ThrowExactly<ArgumentException>().WithParameterName(nameof(Block.Location));
        changeKind.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(Block.Kind));
        changeLevel.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(Block.HeadingLevel));
    }

    [Fact]
    public void Create_PdfRegionWithNonpositivePage_RejectsPage()
    {
        Action create = () => _ = new PdfRegion(0, 0, 0, 10, 10);

        create.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("PageNumber");
    }

    [Theory]
    [InlineData(3, 0, 2, 2, nameof(PdfRegion.Left))]
    [InlineData(0, 3, 2, 2, nameof(PdfRegion.Bottom))]
    [InlineData(double.NaN, 0, 2, 2, nameof(PdfRegion.Left))]
    [InlineData(0, double.NegativeInfinity, 2, 2, nameof(PdfRegion.Bottom))]
    [InlineData(0, 0, double.PositiveInfinity, 2, nameof(PdfRegion.Right))]
    [InlineData(0, 0, 2, double.NaN, nameof(PdfRegion.Top))]
    public void Create_InvalidPdfCoordinates_RejectsRegion(
        double left, double bottom, double right, double top, string parameter)
    {
        Action create = () => _ = new PdfRegion(1, left, bottom, right, top);

        create.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(parameter);
    }

    [Fact]
    public void With_PdfCoordinatesChange_RequiresFiniteOrderedBounds()
    {
        var region = new PdfRegion(1, -1, -2, 0, 0);

        PdfRegion point = region with { PageNumber = 2, Left = 0, Bottom = 0 };
        Action changePage = () => _ = region with { PageNumber = 0 };
        Action changeLeft = () => _ = region with { Left = 1 };
        Action changeBottom = () => _ = region with { Bottom = 1 };
        Action changeRight = () => _ = region with { Right = -2 };
        Action changeTop = () => _ = region with { Top = double.PositiveInfinity };

        point.Should().Be(new PdfRegion(2, 0, 0, 0, 0));
        changePage.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(PdfRegion.PageNumber));
        changeLeft.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(PdfRegion.Left));
        changeBottom.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(PdfRegion.Bottom));
        changeRight.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(PdfRegion.Right));
        changeTop.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(PdfRegion.Top));
    }

    [Theory]
    [InlineData(-1, 0, "start")]
    [InlineData(1, 0, "end")]
    public void Create_InvalidHighlightRange_RejectsOffset(int start, int end, string parameterName)
    {
        Action create = () => _ = new TextRange(start, end);

        create.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(parameterName);
    }

    [Fact]
    public void With_TextRangeOffsetsChange_EnforcesHalfOpenBounds()
    {
        var range = new TextRange(1, 4);

        TextRange point = range with { Start = 3, End = 3 };
        Action changeStart = () => _ = range with { Start = 5 };
        Action changeEnd = () => _ = range with { End = 0 };

        point.Should().Be(new TextRange(3, 3));
        changeStart.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(TextRange.Start));
        changeEnd.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(TextRange.End));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Create_WeightsAtClosedBounds_PreservesWeights(double weight)
    {
        new QueryExpansion("term", MatchKind.Exact, weight).Weight.Should().Be(weight);
        new ThesaurusRelation("from", ["to"], ThesaurusRelationType.Synonym, weight, ThesaurusDirection.Both)
            .Weight.Should().Be(weight);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(1.01)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Create_InvalidWeights_RejectsWeights(double weight)
    {
        Action expansion = () => _ = new QueryExpansion("term", MatchKind.Exact, weight);
        Action relation = () => _ = new ThesaurusRelation(
            "from", ["to"], ThesaurusRelationType.Synonym, weight, ThesaurusDirection.Both);

        expansion.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("Weight");
        relation.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("Weight");
    }

    [Fact]
    public void Create_SearchQueryWithTextOnly_UsesDefaultControls()
    {
        var query = new SearchQuery("payment");

        query.Mode.Should().Be(SearchMode.Smart);
        query.Sensitivity.Should().Be(SearchSensitivity.Medium);
        query.MaxResults.Should().Be(20);
    }

    [Fact]
    public void Create_SearchQueryWithNonpositiveLimit_RejectsLimit()
    {
        Action create = () => _ = new SearchQuery("payment", MaxResults: 0);

        create.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("MaxResults");
    }

    [Fact]
    public void With_ValidatedWeightsAndResultLimitChange_PreservesValidation()
    {
        var expansion = new QueryExpansion("term", MatchKind.Exact, 1);
        var relation = new ThesaurusRelation("from", ["to"], ThesaurusRelationType.Synonym, 1, ThesaurusDirection.Both);
        var query = new SearchQuery("payment");

        Action changeExpansion = () => _ = expansion with { Weight = double.NaN };
        Action changeRelation = () => _ = relation with { Weight = 1.01 };
        Action changeLimit = () => _ = query with { MaxResults = 0 };

        (expansion with { Weight = 0 }).Weight.Should().Be(0);
        (relation with { Weight = 0.5 }).Weight.Should().Be(0.5);
        (query with { MaxResults = 5 }).MaxResults.Should().Be(5);
        changeExpansion.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(QueryExpansion.Weight));
        changeRelation.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(ThesaurusRelation.Weight));
        changeLimit.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(SearchQuery.MaxResults));
    }

    [Fact]
    public void Create_DocumentProcessingFailure_PreservesCodeAndCause()
    {
        var cause = new IOException("Read failed.");
        var error = new DocumentProcessingException(DocumentErrorCode.CorruptedIndex, "Index could not be opened.", cause);

        error.Code.Should().Be(DocumentErrorCode.CorruptedIndex);
        error.Message.Should().Be("Index could not be opened.");
        error.InnerException.Should().BeSameAs(cause);
        error.RequiredBytes.Should().BeNull();
    }

    [Fact]
    public void Create_InsufficientDiskSpace_PreservesRequiredBytes()
    {
        const long requiredBytes = 5_000_000_000;

        var error = new DocumentProcessingException(
            DocumentErrorCode.InsufficientDiskSpace, "Insufficient storage.", requiredBytes: requiredBytes);

        error.Code.Should().Be(DocumentErrorCode.InsufficientDiskSpace);
        error.RequiredBytes.Should().Be(requiredBytes);
    }
}
