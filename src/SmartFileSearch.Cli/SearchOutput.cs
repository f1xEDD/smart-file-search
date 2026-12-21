using System.Globalization;
using System.Text.Json.Serialization;
using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Cli;

/// <summary>Search JSON v1. The document ID is a GUID. Results are ranked best-first and
/// notices contain a stable code and its ordered arguments. An empty search returns an empty array.</summary>
internal sealed record SearchOutput(int SchemaVersion, Guid DocumentId, bool NoRelevantResults,
    HitOutput[] Results, NoticeOutput[] Notices)
{
    public static SearchOutput Create(Guid docId, SearchResponse response, bool explain, bool russian) =>
        new(1, docId, response.NoRelevantResults,
            [.. response.Results.Select((hit, index) => HitOutput.Create(hit, explain, russian, index))],
            [.. response.Notices.Select(notice => new NoticeOutput(notice.Code.ToString(), [.. notice.Args]))]);

    public string Format(bool russian) => NoRelevantResults
        ? (russian ? "Нет релевантных результатов." : "No relevant results.")
        : string.Join(Environment.NewLine + Environment.NewLine,
            Results.Select((hit, index) => hit.Format(index + 1, russian)));
}

internal sealed record NoticeOutput(string Code, string[] Arguments);

/// <summary>The full excerpt and its preview, relevance tier, section headings and source location.
/// Offsets are zero-based UTF-16 with an exclusive end. Pages are one-based and inclusive.
/// Explanation is null unless requested. Enum-valued fields use stable string names.</summary>
internal sealed record HitOutput(int[] FragmentIds, string Text, string Snippet, RangeOutput SnippetRange,
    RangeOutput[] Highlights, long CharStart, long CharEnd,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PageStart,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PageEnd, string[] SectionPath,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? LineStart,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? LineEnd,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ParagraphIndex,
    double Score, string RelevanceTier, string? Explanation,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConceptMatchOutput[]? ConceptMatches)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SemanticOnly { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LexicalRank { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SemanticRank { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? Similarity { get; init; }

    public static HitOutput Create(SearchResult hit, bool explain, bool russian, int index) => new(
        [.. hit.FragmentIds], hit.Text, hit.Text[hit.SnippetRange.Start..hit.SnippetRange.End],
        new RangeOutput(hit.SnippetRange.Start, hit.SnippetRange.End),
        [.. hit.Highlights.Select(range => new RangeOutput(range.Start, range.End))],
        hit.Location.CharStart, hit.Location.CharEnd, hit.Location.PageStart, hit.Location.PageEnd,
        [.. hit.SectionPath.Headings], hit.Location.LineStart, hit.Location.LineEnd, hit.Location.ParagraphIndex,
        hit.Score, hit.RelevanceTier.ToString(),
        explain ? Explain(hit.Explanation, russian) : null,
        explain ? [.. hit.Explanation.ConceptMatches.Select(match => new ConceptMatchOutput(match.ConceptIndex,
            match.Original, match.MatchedForm, match.Kind.ToString(), match.Contribution, match.InHeading))] : null)
        {
            SemanticOnly = hit.SemanticOnly,
            LexicalRank = explain && !hit.SemanticOnly ? hit.Explanation.LexicalRank ?? index + 1 : null,
            SemanticRank = explain || hit.SemanticOnly ? hit.Explanation.SemanticRank : null,
            Similarity = explain || hit.SemanticOnly ? hit.Explanation.SemanticSimilarity : null
        };

    public string Format(int rank, bool russian)
    {
        string location = (PageStart, ParagraphIndex, LineStart) switch
        {
            (int page, _, _) => russian ? $" (стр. {page}–{PageEnd})" : $" (pp. {page}–{PageEnd})",
            (_, int paragraph, _) => russian ? $" (абзац {paragraph + 1})" : $" (paragraph {paragraph + 1})",
            (_, _, int line) => russian ? $" (строки {line}–{LineEnd})" : $" (lines {line}–{LineEnd})",
            _ => ""
        };
        string heading = SectionPath.Length == 0 ? "" : $" {string.Join(" / ", SectionPath)}";
        string marker = SemanticOnly ? russian ? " · Найдено по смыслу" : " · Found by meaning" : "";
        string summary = FormattableString.Invariant($"{rank}. [{RelevanceTier} {Score:F3}]{location}{heading}{marker}");
        if (Explanation is null)
        {
            return $"{summary}{Environment.NewLine}{Snippet}";
        }

        string lexical = LexicalRank?.ToString(CultureInfo.InvariantCulture) ?? "—";
        string semantic = SemanticRank?.ToString(CultureInfo.InvariantCulture) ?? "—";
        string cosine = Similarity?.ToString("F5", CultureInfo.InvariantCulture) ?? "—";
        string ranks = russian ? $"Словарный ранг {lexical}, смысловой ранг {semantic}, косинус {cosine}"
            : $"Lexical rank {lexical}, semantic rank {semantic}, cosine {cosine}";
        return $"{summary}{Environment.NewLine}{Snippet}{Environment.NewLine}{Explanation}{Environment.NewLine}{ranks}";
    }

    private static string Explain(MatchExplanation evidence, bool russian)
    {
        if (evidence.ConceptMatches.IsEmpty && evidence.SemanticSimilarity.HasValue)
        {
            return russian ? "Найдено по смыслу" : "Found by meaning";
        }

        string features = russian
            ? FormattableString.Invariant($"BM25 {evidence.Bm25Contribution:F3}, покрытие {evidence.CoverageContribution:F3}, фраза {evidence.PhraseContribution:F3}, близость {evidence.ProximityContribution:F3}, заголовок {evidence.HeadingContribution:F3}, отрицание {evidence.NegationContribution:F3}, штраф за опечатки {evidence.TypoPenalty:F3}")
            : FormattableString.Invariant($"BM25 {evidence.Bm25Contribution:F3}, coverage {evidence.CoverageContribution:F3}, phrase {evidence.PhraseContribution:F3}, proximity {evidence.ProximityContribution:F3}, heading {evidence.HeadingContribution:F3}, negation {evidence.NegationContribution:F3}, typo penalty {evidence.TypoPenalty:F3}");
        var concepts = evidence.ConceptMatches.Select(match => FormattableString.Invariant(
            $"{match.Original} → {match.MatchedForm} ({MatchLabel(match.Kind, russian)}, {match.Contribution:F3})"));
        return string.Join(Environment.NewLine, concepts.Append(features));
    }

    private static string MatchLabel(MatchKind kind, bool russian) => russian ? kind switch
    {
        MatchKind.Exact => "точное совпадение",
        MatchKind.Morphological => "словоформа",
        MatchKind.Synonym => "синоним",
        MatchKind.Abbreviation => "аббревиатура",
        MatchKind.Translation => "перевод",
        MatchKind.Typo => "исправление опечатки",
        MatchKind.Related => "связанный термин",
        MatchKind.Partial => "частичное совпадение",
        _ => kind.ToString()
    } : kind.ToString();
}

internal sealed record RangeOutput(int Start, int End);

internal sealed record ConceptMatchOutput(int ConceptIndex, string Original, string MatchedForm, string Kind,
    double Contribution, bool InHeading);
