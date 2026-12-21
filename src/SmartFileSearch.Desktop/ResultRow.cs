using CommunityToolkit.Mvvm.ComponentModel;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Desktop.Resources;
using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Desktop;

public sealed partial class ResultRow : ObservableObject
{
    private readonly FileFormat _format;

    private ResultRow(int index, SearchResult result, FileFormat format, LocalizedText text)
    {
        Index = index;
        Result = result;
        _format = format;
        Localize(text);
    }

    public int Index { get; }
    public SearchResult Result { get; }
    public bool SecondBar => Result.RelevanceTier is RelevanceTier.High or RelevanceTier.Medium;
    public bool ThirdBar => Result.RelevanceTier == RelevanceTier.High;
    public string Tier { get; private set; } = string.Empty;
    public string Location { get; private set; } = string.Empty;
    public string? HeadingNotice { get; private set; }
    public bool ShowHeadingNotice => HeadingNotice is not null;
    public string? SemanticLabel => Result.SemanticOnly ? Labels["SearchFoundByMeaning"] : null;
    public LocalizedText Labels { get; private set; } = null!;
    public IReadOnlyList<ExplanationRow> Concepts { get; private set; } = [];
    public IReadOnlyList<string> Features { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowExplanation), nameof(ExplanationLabel))]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowExplanation), nameof(ExplanationLabel))]
    public partial bool ExplanationOpen { get; set; }

    public bool ShowExplanation => IsSelected && ExplanationOpen;
    public string ExplanationLabel => Labels[ShowExplanation ? "SearchCollapseExplanation" : "SearchExplain"];

    partial void OnIsSelectedChanged(bool value)
    {
        if (!value)
        {
            ExplanationOpen = false;
        }
    }

    internal static IReadOnlyList<ResultRow> CreateRows(SearchResponse? response, FileFormat format, LocalizedText text) =>
        response?.Results.Select((result, index) => new ResultRow(index, result, format, text)).ToArray() ?? [];

    internal static ResultRow CreateCitation(int index, SearchResult source, FileFormat format, LocalizedText text) =>
        new(index, source, format, text);

    internal void Localize(LocalizedText text)
    {
        Labels = text;
        Tier = text["SearchTier" + Result.RelevanceTier];
        Location = FormatLocation(Result.Location, Result.SectionPath, _format, text);

        var explanation = Result.Explanation;
        HeadingNotice = Result.Highlights.IsEmpty && explanation.ConceptMatches.Any(match => match.InHeading)
            ? text["SearchHeadingNotice"] : null;
        double maximum = explanation.ConceptMatches.IsEmpty ? 0 : explanation.ConceptMatches.Max(match => match.Contribution);
        Concepts = explanation.ConceptMatches.Select(match => new ExplanationRow(match.Original,
            match.InHeading ? text.Format("SearchMatchInHeading", match.MatchedForm) : match.MatchedForm,
            text["SearchMatch" + match.Kind], text[ContributionKey(match.Contribution, maximum)])).ToArray();
        var features = new List<string>();
        if (Result.SemanticOnly) features.Add(text["SearchFoundByMeaning"]);
        if (explanation.ProximityContribution > 0) features.Add(text["SearchFeatureProximity"]);
        if (explanation.HeadingContribution > 0) features.Add(text["SearchFeatureHeading"]);
        if (explanation.PhraseContribution > 0) features.Add(text["SearchFeaturePhrase"]);
        if (explanation.NegationConsidered) features.Add(text["SearchFeatureNegation"]);
        if (explanation.TypoPenalty > 0 || explanation.ConceptMatches.Any(match => match.Kind == MatchKind.Typo))
        {
            features.Add(text["SearchFeatureTypo"]);
        }

        Features = features;
        OnPropertyChanged(nameof(Labels));
        OnPropertyChanged(nameof(Tier));
        OnPropertyChanged(nameof(Location));
        OnPropertyChanged(nameof(HeadingNotice));
        OnPropertyChanged(nameof(ShowHeadingNotice));
        OnPropertyChanged(nameof(SemanticLabel));
        OnPropertyChanged(nameof(Concepts));
        OnPropertyChanged(nameof(Features));
        OnPropertyChanged(nameof(ExplanationLabel));
    }

    private static string ContributionKey(double contribution, double maximum) =>
        maximum <= 0 ? "SearchContributionLow"
            : contribution >= maximum * (2d / 3d) ? "SearchContributionHigh"
            : contribution >= maximum / 3d ? "SearchContributionMedium" : "SearchContributionLow";

    internal static string FormatLocation(SourceLocation location, SectionPath sectionPath, FileFormat format, LocalizedText text)
    {
        var headings = sectionPath.Headings;
        string? heading = headings.IsEmpty ? null : format switch
        {
            FileFormat.Docx => string.Join(" › ", headings),
            FileFormat.Pdf or FileFormat.Markdown => headings[^1],
            _ => null
        };
        string? coordinates = format switch
        {
            FileFormat.Pdf when location.PageStart is int page && location.PageEnd is int end =>
                page == end ? text.Format("SearchPage", page) : text.Format("SearchPages", page, end),
            FileFormat.Docx when location.ParagraphIndex is int paragraph => text.Format("SearchParagraph", paragraph + 1),
            FileFormat.Txt or FileFormat.Markdown when location.LineStart is int line && location.LineEnd is int end =>
                line == end ? text.Format("SearchLine", line) : text.Format("SearchLines", line, end),
            _ => null
        };
        return (heading, coordinates) switch
        {
            (null, null) => text["SearchLocationUnavailable"],
            (null, _) => coordinates!,
            (_, null) => heading,
            _ when format == FileFormat.Docx => text.Format("SearchLocationPair", heading, coordinates),
            _ => text.Format("SearchLocationPair", coordinates, heading)
        };
    }
}

public sealed record ExplanationRow(string Query, string Matched, string Kind, string Contribution);
