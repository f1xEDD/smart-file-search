namespace SmartFileSearch.Search.Analysis;

public static class SearchFields
{
    public const string Exact = "exact";
    public const string Stem = "stem";
    public const string Lemma = "lemma";
    public const string Ngram = "ngram";
    public const string Heading = "heading";
    public const string HeadingLemma = "heading_lemma";

    /// <summary>Bump this version whenever an analysis rule changes.</summary>
    public const int AnalyzerVersion = 2;
}
