using AwesomeAssertions;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Thesaurus;
using Xunit;

namespace SmartFileSearch.UnitTests.Search.Thesaurus;

public sealed class ThesaurusIndexTests
{
    [Fact]
    [Trait("AC", "AC-24")]
    public void Lookup_SynonymChain_ReturnsOnlyDirectNeighbors()
    {
        var index = CreateIndex(
            new("A", ["B"], ThesaurusRelationType.Synonym, 0.8, ThesaurusDirection.Both),
            new("B", ["C"], ThesaurusRelationType.Synonym, 0.8, ThesaurusDirection.Both));

        index.Lookup("A").Select(match => match.TargetTerm).Should().Equal("B");
        index.Lookup("B").Select(match => match.TargetTerm).Should().Equal("A", "C");
        index.Lookup("C").Select(match => match.TargetTerm).Should().Equal("B");
    }

    [Fact]
    [Trait("AC", "AC-24")]
    public void Lookup_ForwardRelation_OnlyMatchesFromTerm()
    {
        var index = CreateIndex(new ThesaurusRelation("пройти", ["провести"],
            ThesaurusRelationType.Related, 0.5, ThesaurusDirection.Forward));

        index.Lookup("пройти").Select(match => match.TargetTerm).Should().Equal("провести");
        index.Lookup("провести").Should().BeEmpty();
    }

    [Theory]
    [InlineData("вендинговые автоматы", "vending")]
    [InlineData("автоматы вендинговые", null)]
    [InlineData("вендинговый", null)]
    [InlineData("вендинговые новые автоматы", null)]
    [InlineData("выдан без оплаты", "невыдача")]
    [InlineData("выдан с оплатой", null)]
    [InlineData("выдан оплаты", null)]
    [InlineData("payments", "invoice")]
    [Trait("AC", "AC-06")]
    public void Lookup_NormalizesEachPhrasePosition_PreservesOrderAndStopWords(string query, string? target)
    {
        var index = CreateIndex(
            new("вендинговый автомат", ["vending"], ThesaurusRelationType.Translation, 0.75, ThesaurusDirection.Both),
            new("выдан без оплаты", ["невыдача"], ThesaurusRelationType.Related, 0.5, ThesaurusDirection.Forward),
            new("payment", ["invoice"], ThesaurusRelationType.Synonym, 0.8, ThesaurusDirection.Both));

        index.Lookup(query).Select(match => match.TargetTerm).Should()
            .Equal(target is null ? [] : [target]);
    }

    [Fact]
    [Trait("AC", "AC-24")]
    public void Lookup_CompetingMatches_SortsByWeightThenTypeThenOrdinalTerm()
    {
        var index = CreateIndex(
            new("A", ["xenon", "zebra"], ThesaurusRelationType.Related, 0.7, ThesaurusDirection.Forward),
            new("A", ["banana", "Apricot"], ThesaurusRelationType.Synonym, 0.7, ThesaurusDirection.Forward),
            new("A", ["cherry"], ThesaurusRelationType.Translation, 0.9, ThesaurusDirection.Forward));

        index.Lookup("a").Select(match => match.TargetTerm).Should()
            .Equal("cherry", "Apricot", "banana", "xenon", "zebra");
    }

    [Theory]
    [InlineData(ThesaurusDirection.Both, 0.1)]
    [InlineData(ThesaurusDirection.Forward, 0.8)]
    [Trait("AC", "AC-24")]
    public void Lookup_ReversedHigherLayerRelation_OverridesOnlyDirectionsItDeclares(
        ThesaurusDirection direction, double expectedForwardWeight)
    {
        var demo = new ThesaurusSource(1, "demo", null, null, true,
            [new("A", ["B"], ThesaurusRelationType.Synonym, 0.8, ThesaurusDirection.Both)], []);
        var user = new ThesaurusSource(1, "user", null, null, true,
            [new("B", ["A"], ThesaurusRelationType.Synonym, 0.1, direction)], []);
        var index = new ThesaurusIndex(new ThesaurusSnapshot([demo, user], [], new NegationMarkers(null, [])));

        index.Lookup("A").Should().ContainSingle().Which.Should().Be(
            ("B", ThesaurusRelationType.Synonym, expectedForwardWeight,
                direction == ThesaurusDirection.Both ? user : demo));
        index.Lookup("B").Should().ContainSingle().Which.Should().Be(
            ("A", ThesaurusRelationType.Synonym, 0.1, user));
    }

    [Fact]
    [Trait("AC", "AC-24")]
    public void Lookup_OverlappingDirectionsInSameLayer_UsesHigherWeight()
    {
        var index = CreateIndex(
            new("A", ["B"], ThesaurusRelationType.Synonym, 0.3, ThesaurusDirection.Both),
            new("A", ["B"], ThesaurusRelationType.Synonym, 0.7, ThesaurusDirection.Forward));

        index.Lookup("A").Should().ContainSingle().Which.Weight.Should().Be(0.7);
        index.Lookup("B").Should().ContainSingle().Which.Weight.Should().Be(0.3);
    }

    [Fact]
    [Trait("AC", "AC-06")]
    public void Lookup_HyphenatedTerm_PartsOccupyTheSamePosition()
    {
        var index = CreateIndex(new ThesaurusRelation("контрольно-кассовая техника", ["ККТ"],
            ThesaurusRelationType.Abbreviation, 0.8, ThesaurusDirection.Forward));

        index.MaxTermTokens.Should().Be(2);
        index.Lookup("контрольно-кассовая техника").Should().ContainSingle().Which.TargetTerm.Should().Be("ККТ");
        index.Lookup("кассовая техника").Should().ContainSingle().Which.TargetTerm.Should().Be("ККТ");
        index.Lookup("контрольно кассовая техника").Should().BeEmpty();
    }

    [Fact]
    [Trait("AC", "AC-24")]
    public void HasTermStartingWith_NormalizedPhrase_ChecksPositionsOfSearchableDirections()
    {
        var index = CreateIndex(new ThesaurusRelation("выдан без оплаты", ["absence of payment"],
            ThesaurusRelationType.Related, 0.5, ThesaurusDirection.Forward));

        index.MaxTermTokens.Should().Be(3);
        index.HasTermStartingWith("выдан без").Should().BeTrue();
        index.HasTermStartingWith("выдан без оплату").Should().BeTrue();
        index.HasTermStartingWith("выдан оплаты").Should().BeFalse();
        index.HasTermStartingWith("выдан без оплаты товара").Should().BeFalse();
        index.HasTermStartingWith("absence").Should().BeFalse();
        index.HasTermStartingWith("").Should().BeFalse();
        CreateIndex().MaxTermTokens.Should().Be(0);
    }

    private static ThesaurusIndex CreateIndex(params ThesaurusRelation[] relations)
    {
        var source = new ThesaurusSource(1, "test", null, null, true, [.. relations], []);
        return new ThesaurusIndex(new ThesaurusSnapshot([source], [], new NegationMarkers(null, [])));
    }
}
