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
    [InlineData("""{"relations":["legacy-looking"]}""", ThesaurusDiagnosticCode.UnsupportedSchemaVersion)]
    [InlineData("""{"schemaVersion":1, """, ThesaurusDiagnosticCode.ParseError)]
    [InlineData("""{"term":["target"]} []""", ThesaurusDiagnosticCode.ParseError)]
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
                { "from": "чек", "to": ["receipt", " ", 4, "квитанция"], "type": "synonym", "weight": 1 },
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
            new ThesaurusDiagnostic(path, 8, ThesaurusDiagnosticCode.ParseError, "чек"),
            new ThesaurusDiagnostic(path, 9, ThesaurusDiagnosticCode.DuplicateTerm, "receipt"),
            new ThesaurusDiagnostic(path, 10, ThesaurusDiagnosticCode.DuplicateTerm, "платеж"));
        source!.Relations.Select(relation => (relation.From, relation.Weight)).Should()
            .Equal(("оплата", 0.0), ("чек", 1.0));
        source.Relations[0].To.Should().Equal("платёж");
        source.Relations[1].To.Should().Equal("receipt", "квитанция");
    }

    [Theory]
    [InlineData("""{"\uD800":["broken"],"term":["\uD800","alias"],"other":["extra"]}""")]
    [InlineData("""
        {"relations":[
          {"from":"\uD800","to":["broken"],"type":"related"},
          {"from":"term","to":["\uD800","alias"],"type":"related"},
          {"from":"other","to":["extra"],"type":"related"}],"schemaVersion":1}
        """)]
    [InlineData("""
        {"schemaVersion":1,"relations":[
          {"from":"broken","to":["ignored"],"type":"related","direction":"\uD800"},
          {"from":"term","to":["\uD800","alias"],"type":"related"},
          {"from":"other","to":["extra"],"type":"related"}]}
        """)]
    [Trait("AC", "AC-30")]
    public async Task LoadAsync_InvalidUnicodeString_ReportsEntryAndPreservesOtherValues(string json)
    {
        using var files = new ThesaurusTestFiles();
        CancellationToken token = TestContext.Current.CancellationToken;
        string path = await files.WriteAsync("unicode.json", json, token);

        var (source, diagnostics) = await new ThesaurusLoader().LoadAsync(path, true, token);

        source!.Relations.Select(relation => (relation.From, relation.To.Single())).Should()
            .Equal(("term", "alias"), ("other", "extra"));
        diagnostics.Should().Equal(
            new ThesaurusDiagnostic(path, 0, ThesaurusDiagnosticCode.ParseError, null),
            new ThesaurusDiagnostic(path, 1, ThesaurusDiagnosticCode.ParseError, "term"));
    }

    [Fact]
    [Trait("AC", "AC-30")]
    public async Task LoadAsync_LemmaSelfRelationAndReversedBoth_RejectsOnlyDuplicateTargets()
    {
        using var files = new ThesaurusTestFiles();
        CancellationToken token = TestContext.Current.CancellationToken;
        string path = await files.WriteAsync("duplicates.json", """
            {"schemaVersion":1,"relations":[
              {"from":"оплата","to":["оплаты","платёж"],"type":"synonym"},
              {"from":"платежа","to":["оплата","payment"],"type":"synonym"},
              {"from":"выдан","to":["выданный","выдача"],"type":"synonym"},
              {"from":"A","to":["B"],"type":"related"},
              {"from":"B","to":["A"],"type":"related"}
            ]}
            """, token);

        var (source, diagnostics) = await new ThesaurusLoader().LoadAsync(path, true, token);

        diagnostics.Should().Equal(
            new ThesaurusDiagnostic(path, 0, ThesaurusDiagnosticCode.DuplicateTerm, "оплаты"),
            new ThesaurusDiagnostic(path, 1, ThesaurusDiagnosticCode.DuplicateTerm, "оплата"),
            new ThesaurusDiagnostic(path, 2, ThesaurusDiagnosticCode.DuplicateTerm, "выданный"));
        source!.Relations.Select(relation => relation.To.Single()).Should().Equal("платёж", "payment", "выдача", "B", "A");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [Trait("AC", "AC-30")]
    public async Task LoadAsync_FileSizeAtAndAboveLimit_AcceptsOnlyWithinLimit(int excess)
    {
        const int limit = 16 * 1024 * 1024;
        using var files = new ThesaurusTestFiles();
        CancellationToken token = TestContext.Current.CancellationToken;
        const string prefix = """{"term":["alias"]}""";
        string path = await files.WriteAsync("size.json", prefix + new string(' ', limit + excess - prefix.Length),
            token);

        var (source, diagnostics) = await new ThesaurusLoader().LoadAsync(path, true, token);

        if (excess == 0)
        {
            diagnostics.Should().BeEmpty();
            source!.Relations.Should().ContainSingle().Which.To.Should().Equal("alias");
        }
        else
        {
            source.Should().BeNull();
            diagnostics.Should().Equal(new ThesaurusDiagnostic(path, null, ThesaurusDiagnosticCode.ParseError, null));
        }
    }

    [Theory]
    [InlineData(64)]
    [InlineData(66)]
    [Trait("AC", "AC-30")]
    public async Task LoadAsync_TargetsAtAndAboveLimit_KeepsFirst64AndNextRelation(int targetCount)
    {
        using var files = new ThesaurusTestFiles();
        CancellationToken token = TestContext.Current.CancellationToken;
        string[] targets = [.. Enumerable.Range(0, targetCount).Select(index => $"target-{index}")];
        string values = System.Text.Json.JsonSerializer.Serialize(targets);
        string path = await files.WriteAsync("targets.json", $$"""
            {"schemaVersion":1,"relations":[
              {"from":"term","to":{{values}},"type":"related"},
              {"from":"next","to":["other"],"type":"related"}
            ]}
            """, token);

        var (source, diagnostics) = await new ThesaurusLoader().LoadAsync(path, true, token);

        diagnostics.Should().Equal(targetCount > 64
            ? [new ThesaurusDiagnostic(path, 0, ThesaurusDiagnosticCode.ParseError, "term")]
            : []);
        source!.Relations[0].To.Should().Equal(targets.Take(64));
        source.Relations[1].To.Should().Equal("other");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-30")]
    public async Task LoadAsync_RelationsAboveLimit_LoadsFirst100000InBothFormats(bool schema)
    {
        using var files = new ThesaurusTestFiles();
        CancellationToken token = TestContext.Current.CancellationToken;
        var entries = Enumerable.Range(0, 100_002).Select(index => schema
            ? $$"""{"from":"source-{{index}}","to":["target"],"type":"related"}"""
            : $$""" "source-{{index}}":["target"] """);
        string relations = string.Join(',', entries);
        string path = await files.WriteAsync("relations.json", schema
            ? $$"""{"relations":[{{relations}}],"schemaVersion":1}"""
            : $$"""{ {{relations}} }""", token);

        var (source, diagnostics) = await new ThesaurusLoader().LoadAsync(path, true, token);

        diagnostics.Should().Equal(new ThesaurusDiagnostic(path, 100_000, ThesaurusDiagnosticCode.ParseError, null));
        source!.Relations.Should().HaveCount(100_000);
        source.Relations[^1].From.Should().Be("source-99999");
    }
}
