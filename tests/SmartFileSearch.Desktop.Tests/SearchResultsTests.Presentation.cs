using System.Collections.Immutable;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Desktop.Resources;
using Xunit;
using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class SearchResultsTests
{
    [Theory]
    [InlineData(AppLanguage.En, "Could not load the dictionary")]
    [InlineData(AppLanguage.Ru, "Не удалось загрузить словарь")]
    public void Present_DictionaryLoadWarning_UsesLocalizedMessage(AppLanguage language, string expected)
    {
        var text = new LocalizedText(language);

        Assert.Equal($"linked.json · {expected}", text.Format("WarningDetails", "linked.json", text["ParseError"]));
    }

    [Theory]
    [Trait("AC", "AC-29")]
    [InlineData(RelevanceTier.High, "High", "Высокая", true, true)]
    [InlineData(RelevanceTier.Medium, "Medium", "Средняя", true, false)]
    [InlineData(RelevanceTier.Low, "Low", "Низкая", false, false)]
    public void Present_Tier_UsesLocalizedWordAndDistinctFilledBars(RelevanceTier tier, string english, string russian,
        bool second, bool third)
    {
        var row = Present(NewResult("synthetic", tier: tier), FileFormat.Txt);
        Assert.Equal(english, row.Tier);
        Assert.Equal((second, third), (row.SecondBar, row.ThirdBar));
        row.Localize(new(AppLanguage.Ru));
        Assert.Equal(russian, row.Tier);
    }

    [Theory]
    [Trait("AC", "AC-10")]
    [InlineData(FileFormat.Pdf, 4, "p. 4 · Procedures", "стр. 4 · Procedures")]
    [InlineData(FileFormat.Pdf, 8, "pp. 4–8 · Procedures", "стр. 4–8 · Procedures")]
    [InlineData(FileFormat.Docx, 4, "Manual › Procedures · para. 4", "Manual › Procedures · абз. 4")]
    [InlineData(FileFormat.Txt, 4, "line 4", "строка 4")]
    [InlineData(FileFormat.Txt, 8, "lines 4–8", "строки 4–8")]
    [InlineData(FileFormat.Markdown, 4, "line 4 · Procedures", "строка 4 · Procedures")]
    [InlineData(FileFormat.Markdown, 8, "lines 4–8 · Procedures", "строки 4–8 · Procedures")]
    public void Present_SourceLocation_UsesFormatSpecificCoordinates(FileFormat format, int last, string english, string russian)
    {
        var row = Present(NewResult("sample") with
        {
            Location = new SourceLocation(0, 6, 4, last, 4, last, paragraphIndex: 3),
            SectionPath = new(["Manual", "Procedures"])
        }, format);
        Assert.Equal(english, row.Location);
        row.Localize(new(AppLanguage.Ru));
        Assert.Equal(russian, row.Location);
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public void Split_NonZeroSnippetStartAndDensestThreeLines_PreserveExactHighlightedOffsets()
    {
        string prefix = "A quick note. ";
        string[] lines = ["First line of text.\n", "Only one match here.\n", "No matches on this line.\n",
            "The payment order lists a refund.\n", "A partial refund follows that payment.\n", "End of section.\n",
            "Further content on the next page."];
        string text = prefix + string.Concat(lines) + " Another topic.";
        var starts = new List<int> { 0 };
        foreach (var line in lines)
        {
            starts.Add(starts[^1] + line.Length);
        }

        ImmutableArray<TextRange> highlights = [At("match"), At("payment"), At("refund"),
            At("refund", occurrence: 2), At("payment", occurrence: 2)];
        var result = NewResult(text, highlights: highlights) with
        {
            SnippetRange = new(prefix.Length, prefix.Length + starts[^1])
        };
        var window = HighlightedText.DensestWindow(result, starts);
        Assert.Equal(prefix.Length + starts[2], window.Start);
        Assert.Equal(prefix.Length + starts[5] - 1, window.End);
        var parts = HighlightedText.Split(result, window).ToArray();
        Assert.Equal(["payment", "refund", "refund", "payment"], parts.Where(part => part.Marked).Select(part => part.Text));
        Assert.Equal($"…{text[window.Start..window.End]}…", string.Concat(parts.Select(part => part.Text)));
        Assert.Equal(text, string.Concat(HighlightedText.Split(result, new(0, text.Length)).Select(part => part.Text)));

        TextRange At(string term, int occurrence = 1)
        {
            int start = text.IndexOf(term, StringComparison.Ordinal);
            if (occurrence == 2)
            {
                start = text.IndexOf(term, start + term.Length, StringComparison.Ordinal);
            }

            return new(start, start + term.Length);
        }
    }

    [Fact]
    public void Present_ExplanationThresholdsAndFeatures_UsesWordsAtBothBoundaries()
    {
        var explanation = new MatchExplanation(
            [new(0, "payment", "payment", MatchKind.Exact, 9), new(1, "refund", "refund", MatchKind.Exact, 6),
             new(2, "transfer", "transfer", MatchKind.Synonym, 5.9), new(3, "order", "orders", MatchKind.Morphological, 3),
             new(4, "calbration", "calibration", MatchKind.Typo, 2.9)], 0, 0, 1, 1, 1, 0, true, 1);
        var row = Present(NewResult("sample", explanation: explanation), FileFormat.Txt);
        Assert.Equal(["High", "High", "Medium", "Medium", "Low"], row.Concepts.Select(concept => concept.Contribution));
        Assert.Contains(new ExplanationRow("order", "orders", "Word form", "Medium"), row.Concepts);
        Assert.Equal(["Matches are close together", "Matched a heading", "Matched a phrase", "Negation considered", "Typo considered"],
            row.Features);
        row.Localize(new(AppLanguage.Ru));
        Assert.Equal("Низкий", row.Concepts[^1].Contribution);
        Assert.Contains("Учтена опечатка", row.Features);
        var noFeatures = Present(NewResult("sample"), FileFormat.Txt);
        Assert.Empty(noFeatures.Features);
        var penaltyOnly = Present(NewResult("sample", explanation: explanation with
        {
            ConceptMatches = [], PhraseContribution = 0, ProximityContribution = 0, HeadingContribution = 0,
            NegationConsidered = false, NegationContribution = 0, TypoPenalty = 1
        }), FileFormat.Txt);
        Assert.Equal("Typo considered", Assert.Single(penaltyOnly.Features));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Present_NonPositiveConceptContributions_LabelsEveryConceptLow(double maximum)
    {
        var explanation = new MatchExplanation(
            [new(0, "payment", "payment", MatchKind.Exact, maximum), new(1, "refund", "refund", MatchKind.Exact, maximum)],
            0, 0, 0, 0, 0, 0, false, 0);
        var row = Present(NewResult("sample", explanation: explanation), FileFormat.Txt);
        Assert.Equal(["Low", "Low"], row.Concepts.Select(concept => concept.Contribution));
    }

    [Theory]
    [Trait("AC", "AC-18")]
    [Trait("AC", "AC-16")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Present_HeadingEvidence_LocalizesMarkerAndShowsNoticeOnlyWithoutHighlights(bool inHeading, bool hasHighlights)
    {
        var explanation = new MatchExplanation(
            [new(0, "calibration", "Calibration", MatchKind.Exact, 1) { InHeading = inHeading }], 0, 0, 0, 0, 1, 0, false, 0);
        var row = Present(NewResult("sample", highlights: hasHighlights ? [new(0, 6)] : [],
            explanation: explanation), FileFormat.Markdown);
        bool showNotice = inHeading && !hasHighlights;

        Assert.Equal(showNotice, row.ShowHeadingNotice);
        Assert.Equal(showNotice ? "Query words found in the section heading" : null, row.HeadingNotice);
        Assert.Equal(inHeading ? "Calibration (in heading)" : "Calibration", Assert.Single(row.Concepts).Matched);
        row.Localize(new(AppLanguage.Ru));
        Assert.Equal(showNotice, row.ShowHeadingNotice);
        Assert.Equal(showNotice ? "Слова запроса найдены в заголовке раздела" : null, row.HeadingNotice);
        Assert.Equal(inHeading ? "Calibration (в заголовке)" : "Calibration", Assert.Single(row.Concepts).Matched);
    }

    private static ResultRow Present(SearchResult result, FileFormat format) =>
        Assert.Single(ResultRow.CreateRows(Success(result).Response, format, new LocalizedText(AppLanguage.En)));
}
