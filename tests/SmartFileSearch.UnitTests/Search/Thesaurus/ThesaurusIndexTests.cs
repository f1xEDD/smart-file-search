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

    private static ThesaurusIndex CreateIndex(params ThesaurusRelation[] relations)
    {
        var source = new ThesaurusSource(1, "test", null, null, true, [.. relations], []);
        return new ThesaurusIndex(new ThesaurusSnapshot([source], [], new NegationMarkers(null, [])));
    }
}
