using AwesomeAssertions;
using SmartFileSearch.Core.Search;
using Xunit;

namespace SmartFileSearch.IntegrationTests.Indexing;

public sealed class IndexSchemaTests
{
    [Fact]
    public async Task FindCandidatesAsync_PhraseWithoutIndexedOffsets_MatchesOnlyAdjacentTerms()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("monthly payment", token);
        await fixture.Index.BuildAsync(record,
            IndexTestLibrary.Fragments(record.DocumentId, "monthly payment", "monthly account payment"), null, token);

        var query = new ParsedQuery([new Concept("monthly payment", ConceptKind.Phrase, false, [])], []);
        var result = await fixture.Index.FindCandidatesAsync(record.DocumentId, query, SearchMode.Exact, 5, token);
        result.Candidates.Should().ContainSingle().Which.Fragment.Text.Should().Be("monthly payment");
    }
}
