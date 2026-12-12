using System.Collections.Immutable;
using AwesomeAssertions;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using Xunit;

using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.UnitTests.Core;

public sealed class ExtractionAndThesaurusContractTests
{
    [Fact]
    public void Create_LayeredSnapshotAndExpansionContext_PreservesSourcesAndResolvedData()
    {
        var builtIn = new ThesaurusSource(1, "built-in", null, null, true, [],
            [new NegationMarkers("ru", ["не"]), new NegationMarkers("en", ["not"])]);
        var user = new ThesaurusSource(1, "user", null, "user.json", false, [],
            [new NegationMarkers("en", ["without"])]);
        var diagnostic = new ThesaurusDiagnostic("user.json", 1, ThesaurusDiagnosticCode.InvalidWeight, "payment");
        var merged = new NegationMarkers(null, ["не", "not"]);
        var snapshot = new ThesaurusSnapshot([builtIn, user], [diagnostic], merged);
        var documentId = Guid.NewGuid();

        var context = new ExpansionContext(documentId, SearchMode.Exact, snapshot);

        context.DocumentId.Should().Be(documentId);
        context.Thesaurus.Should().BeSameAs(snapshot);
        context.Mode.Should().Be(SearchMode.Exact);
        context.Thesaurus.Sources.Should().Equal(builtIn, user);
        context.Thesaurus.Sources[1].IsEnabled.Should().BeFalse();
        context.Thesaurus.NegationMarkers.Language.Should().BeNull();
        context.Thesaurus.NegationMarkers.Markers.Should().Equal("не", "not");
        context.Thesaurus.Diagnostics.Should().Equal(diagnostic);
    }

    [Theory]
    [InlineData(ThesaurusDiagnosticCode.ParseError, null, null)]
    [InlineData(ThesaurusDiagnosticCode.UnsupportedSchemaVersion, null, null)]
    [InlineData(ThesaurusDiagnosticCode.EmptyTerm, 0, "")]
    [InlineData(ThesaurusDiagnosticCode.DuplicateTerm, 1, "payment")]
    [InlineData(ThesaurusDiagnosticCode.InvalidWeight, 2, "payment")]
    [InlineData(ThesaurusDiagnosticCode.InvalidType, 3, "payment")]
    [InlineData(ThesaurusDiagnosticCode.InvalidDirection, 4, "payment")]
    public void Create_ThesaurusIssue_PreservesStructuredDetails(ThesaurusDiagnosticCode code, int? entryIndex, string? term)
    {
        var diagnostic = new ThesaurusDiagnostic("test.json", entryIndex, code, term);

        diagnostic.FilePath.Should().Be("test.json");
        diagnostic.EntryIndex.Should().Be(entryIndex);
        diagnostic.Code.Should().Be(code);
        diagnostic.Term.Should().Be(term);
    }

    [Fact]
    public void Create_ExtractionWarnings_PreservesPagesAndNumericArgument()
    {
        var scan = new ExtractionWarning(ExtractionWarningCode.PartiallyScanned, [3, 7], null);
        var large = new ExtractionWarning(ExtractionWarningCode.LargeDocument, default, 1_500);

        scan.Code.Should().Be(ExtractionWarningCode.PartiallyScanned);
        scan.Pages.Should().Equal(3, 7);
        scan.Value.Should().BeNull();
        large.Code.Should().Be(ExtractionWarningCode.LargeDocument);
        AssertEmpty(large.Pages);
        large.Value.Should().Be(1_500);
        AssertEmpty((scan with { Pages = default }).Pages);
    }

    [Fact]
    public void With_DefaultDictionaryAndSectionArrays_NormalizesToEmpty()
    {
        var markers = new NegationMarkers("en", default);
        var relation = new ThesaurusRelation("from", default, ThesaurusRelationType.Related, 0.5, ThesaurusDirection.Forward);
        var source = new ThesaurusSource(1, "user", null, "user.json", true, default, default);
        var snapshot = new ThesaurusSnapshot(default, default, markers);
        var section = new SectionPath(default);

        AssertEmpty(markers.Markers);
        AssertEmpty(relation.To);
        AssertEmpty(source.Relations);
        AssertEmpty(source.NegationMarkers);
        AssertEmpty(snapshot.Sources);
        AssertEmpty(snapshot.Diagnostics);
        AssertEmpty(section.Headings);
        AssertEmpty((markers with { Markers = default }).Markers);
        AssertEmpty((relation with { To = default }).To);
        ThesaurusSource copiedSource = source with { Relations = default, NegationMarkers = default };
        AssertEmpty(copiedSource.Relations);
        AssertEmpty(copiedSource.NegationMarkers);
        ThesaurusSnapshot copiedSnapshot = snapshot with { Sources = default, Diagnostics = default };
        AssertEmpty(copiedSnapshot.Sources);
        AssertEmpty(copiedSnapshot.Diagnostics);
        AssertEmpty((section with { Headings = default }).Headings);
    }

    [Fact]
    public void Create_IndexStatsForOverlappingFragments_SeparatesCanonicalCharsFromIndexedBytes()
    {
        var stats = new IndexStats(2, 4_000_000_000, 8_000, TimeSpan.FromSeconds(3), 3_000_000_000);

        stats.ExtractedTextChars.Should().Be(3_000_000_000);
        stats.IndexedTextBytes.Should().Be(4_000_000_000);
    }

    [Fact]
    public void Create_OrderedFragments_PreservesNeighboursAtInteriorAndBoundaries()
    {
        var first = new Fragment(0, Guid.NewGuid(), "A", new SectionPath([]), "", new SourceLocation(0, 1), null, 1, 1);
        Fragment middle = first with { FragmentId = 1, Location = new SourceLocation(2, 3), PrevId = 0, NextId = 2 };
        Fragment last = middle with { FragmentId = 2, Location = new SourceLocation(4, 5), PrevId = 1, NextId = null };

        first.PrevId.Should().BeNull();
        first.NextId.Should().Be(middle.FragmentId);
        middle.PrevId.Should().Be(first.FragmentId);
        middle.NextId.Should().Be(last.FragmentId);
        last.PrevId.Should().Be(middle.FragmentId);
        last.NextId.Should().BeNull();
    }

    [Fact]
    public void Parse_ContractWithThesaurusSnapshot_ReturnsSynchronousQuery()
    {
        (typeof(IQueryParser).GetMethod(nameof(IQueryParser.Parse),
            [typeof(SearchQuery), typeof(ThesaurusSnapshot), typeof(CancellationToken)])?.ReturnType).Should().Be<ParsedQuery>();
        (typeof(IQueryExpansionStage).GetMethod(nameof(IQueryExpansionStage.ExpandAsync),
            [typeof(ExpansionContext), typeof(ParsedQuery), typeof(CancellationToken)])?.ReturnType).Should().Be<Task<ParsedQuery>>();
        (typeof(IThesaurusProvider).GetMethod(nameof(IThesaurusProvider.GetSnapshotAsync), [typeof(CancellationToken)])
            ?.ReturnType).Should().Be<Task<ThesaurusSnapshot>>();
    }

    [Fact]
    public void OpenAsync_ContractWithProgress_ExposesFormatAndVersionInputs()
    {
        (typeof(IDocumentLibrary).GetMethod(nameof(IDocumentLibrary.OpenAsync),
            [typeof(string), typeof(IProgress<IndexingProgress>), typeof(CancellationToken)])?.ReturnType).Should().Be<Task<DocumentRecord>>();
        (typeof(IDocumentFormatDetector).GetMethod(nameof(IDocumentFormatDetector.Detect),
            [typeof(string), typeof(ReadOnlySpan<byte>)])?.ReturnType).Should().Be<FileFormat?>();
        (typeof(IDocumentExtractor).GetProperty(nameof(IDocumentExtractor.Format))?.PropertyType).Should().Be<FileFormat>();
        (typeof(IIndexVersionProvider).GetProperty(nameof(IIndexVersionProvider.IndexSchemaVersion))?.PropertyType).Should().Be<int>();
        (typeof(IIndexVersionProvider).GetProperty(nameof(IIndexVersionProvider.AnalyzerVersion))?.PropertyType).Should().Be<int>();
        typeof(DocumentMetadata).GetProperty("CustomProperties").Should().BeNull();
    }

    private static void AssertEmpty<T>(ImmutableArray<T> values)
    {
        values.IsDefault.Should().BeFalse();
        values.Should().BeEmpty();
    }
}
