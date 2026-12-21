using SmartFileSearch.Core.Search;
using SmartFileSearch.Search.Ranking;
using Xunit;

namespace SmartFileSearch.UnitTests;

public sealed class PreviewMatcherTests
{
    [Fact]
    [Trait("AC", "AC-V1")]
    public void Find_ExpandedQuery_UsesPhraseOffsetsAndOmitsExclusions()
    {
        ParsedQuery query = new([new("payment", ConceptKind.Term, false,
            [new("payment", MatchKind.Exact, 1), new("card payment", MatchKind.Phrase, 1)])],
            [new("refund", ConceptKind.Term, false, [new("refund", MatchKind.Exact, 1)])]);
        var token = TestContext.Current.CancellationToken;
        using var matcher = new PreviewMatcher(query, token);
        var hits = matcher.Find("card payment refund payment", token).ToArray();
        Assert.Equal([new TextRange(0, 12), new TextRange(20, 27)], hits);
    }
}
