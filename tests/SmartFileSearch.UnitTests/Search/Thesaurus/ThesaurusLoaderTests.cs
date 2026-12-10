using AwesomeAssertions;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Thesaurus;
using Xunit;

namespace SmartFileSearch.UnitTests.Search.Thesaurus;

public sealed class ThesaurusLoaderTests
{
    [Fact]
    [Trait("AC", "AC-30")]
    public async Task LoadAsync_LegacyFormatPreservesValidTargets_UsesRelatedDefaultsAndReportsKeyIndices()
    {
        using var files = new ThesaurusTestFiles();
        CancellationToken token = TestContext.Current.CancellationToken;
        string path = await files.WriteAsync("legacy.json", """
            {
              "оплата": ["сделка"],
              "": ["возврат"],
              "чек": "квитанция",
              "терминал": ["", "аппарат"],
              "товар": ["продукция"]
            }
            """, token);

        var (source, diagnostics) = await new ThesaurusLoader().LoadAsync(path, true, token);

        source.Should().NotBeNull();
        source!.Relations.Select(relation => (relation.From, relation.To.Single())).Should()
            .Equal(("оплата", "сделка"), ("терминал", "аппарат"), ("товар", "продукция"));
        source.Relations.Should().OnlyContain(relation => relation.Type == ThesaurusRelationType.Related &&
            relation.Direction == ThesaurusDirection.Forward && relation.Weight == 0.5);
        diagnostics.Should().Equal(
            new ThesaurusDiagnostic(path, 1, ThesaurusDiagnosticCode.EmptyTerm, ""),
            new ThesaurusDiagnostic(path, 2, ThesaurusDiagnosticCode.ParseError, "чек"),
            new ThesaurusDiagnostic(path, 3, ThesaurusDiagnosticCode.EmptyTerm, ""));
    }

    [Fact]
    [Trait("AC", "AC-30")]
    public async Task LoadAsync_VersionOneDefaultsComeFromSearchOptions_AssignsConfiguredWeightsAndDirections()
    {
        using var files = new ThesaurusTestFiles();
        CancellationToken token = TestContext.Current.CancellationToken;
        string path = await files.WriteAsync("defaults.json", """
            {
              "schemaVersion": 1, "name": "defaults", "description": "payments",
              "relations": [
                { "from": "A", "to": ["B"], "type": "synonym" },
                { "from": "A", "to": ["C"], "type": "related" },
                { "from": "A", "to": ["D"], "type": "abbreviation" },
                { "from": "A", "to": ["E"], "type": "translation" }
              ]
            }
            """, token);
        var options = new SearchOptions
        {
            SynonymWeight = 0.91, RelatedWeight = 0.41, AbbreviationWeight = 0.81, TranslationWeight = 0.71
        };

        var (source, diagnostics) = await new ThesaurusLoader(options).LoadAsync(path, false, token);

        diagnostics.Should().BeEmpty();
        source.Should().Match<ThesaurusSource>(value => value.SchemaVersion == 1 &&
            value.Name == "defaults" && value.Description == "payments" && value.FilePath == path && !value.IsEnabled);
        source!.Relations.Select(relation => (relation.Type, relation.Weight, relation.Direction)).Should().Equal(
            (ThesaurusRelationType.Synonym, 0.91, ThesaurusDirection.Both),
            (ThesaurusRelationType.Related, 0.41, ThesaurusDirection.Forward),
            (ThesaurusRelationType.Abbreviation, 0.81, ThesaurusDirection.Forward),
            (ThesaurusRelationType.Translation, 0.71, ThesaurusDirection.Both));
    }

    [Theory]
    [InlineData("""{"schemaVersion":2,"relations":[]}""", ThesaurusDiagnosticCode.UnsupportedSchemaVersion)]
    [InlineData("""{"schemaVersion":"1"}""", ThesaurusDiagnosticCode.UnsupportedSchemaVersion)]
    [InlineData("""{"schemaVersion":1, """, ThesaurusDiagnosticCode.ParseError)]
    [InlineData("""{"\uD800":["broken"]}""", ThesaurusDiagnosticCode.ParseError)]
    [InlineData("""{"term":["\uD800"]}""", ThesaurusDiagnosticCode.ParseError)]
    [InlineData("[]", ThesaurusDiagnosticCode.ParseError)]
    [Trait("AC", "AC-30")]
    public async Task LoadAsync_InvalidDocument_SkipsSourceAndReportsFile(
        string json, ThesaurusDiagnosticCode code)
    {
        using var files = new ThesaurusTestFiles();
        CancellationToken token = TestContext.Current.CancellationToken;
        string path = await files.WriteAsync("invalid.json", json, token);

        var (source, diagnostics) = await new ThesaurusLoader().LoadAsync(path, true, token);

        source.Should().BeNull();
        diagnostics.Should().Equal(new ThesaurusDiagnostic(path, null, code, null));
    }

    [Fact]
    [Trait("AC", "AC-30")]
    public async Task LoadAsync_InvalidSchemaRows_ReportsEntryAndKeepsOtherRows()
    {
        using var files = new ThesaurusTestFiles();
        CancellationToken token = TestContext.Current.CancellationToken;
        string path = await files.WriteAsync("rows.json", """
            {
              "schemaVersion": 1,
              "relations": [
                { "from": "оплата", "to": ["платёж"], "type": "synonym", "weight": 0 },
                { "from": "ОПЛАТА", "to": ["платежа"], "type": "synonym" },
                { "from": "чек", "to": ["receipt"], "type": "foo" },
                { "from": "чек", "to": ["receipt"], "type": "synonym", "direction": "reverse" },
                { "from": "чек", "to": ["receipt"], "type": "synonym", "weight": 1.5 },
                { "from": "чек", "to": ["receipt"], "type": "synonym", "weight": -0.1 },
                { "from": "чек", "to": ["receipt"], "type": "synonym", "weight": 1e500 },
                { "from": "чек", "to": ["receipt"], "type": "synonym", "weight": "heavy" },
                { "from": "чек", "to": ["receipt", " "], "type": "synonym" },
                { "from": "чек", "to": ["receipt"], "type": "synonym", "weight": 1 },
                { "from": "платёж", "to": ["платеж"], "type": "synonym" }
              ]
            }
            """, token);

        var (source, diagnostics) = await new ThesaurusLoader().LoadAsync(path, true, token);

        diagnostics.Should().Equal(
            new ThesaurusDiagnostic(path, 1, ThesaurusDiagnosticCode.DuplicateTerm, "платежа"),
            new ThesaurusDiagnostic(path, 2, ThesaurusDiagnosticCode.InvalidType, "чек"),
            new ThesaurusDiagnostic(path, 3, ThesaurusDiagnosticCode.InvalidDirection, "чек"),
            new ThesaurusDiagnostic(path, 4, ThesaurusDiagnosticCode.InvalidWeight, "чек"),
            new ThesaurusDiagnostic(path, 5, ThesaurusDiagnosticCode.InvalidWeight, "чек"),
            new ThesaurusDiagnostic(path, 6, ThesaurusDiagnosticCode.InvalidWeight, "чек"),
            new ThesaurusDiagnostic(path, 7, ThesaurusDiagnosticCode.InvalidWeight, "чек"),
            new ThesaurusDiagnostic(path, 8, ThesaurusDiagnosticCode.EmptyTerm, " "),
            new ThesaurusDiagnostic(path, 10, ThesaurusDiagnosticCode.DuplicateTerm, "платеж"));
        source!.Relations.Select(relation => (relation.From, relation.To.Single(), relation.Weight)).Should()
            .Equal(("оплата", "платёж", 0.0), ("чек", "receipt", 1.0));
    }
}
