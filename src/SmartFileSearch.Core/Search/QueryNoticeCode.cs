namespace SmartFileSearch.Core.Search;

/// <summary>Identifies a localizable notice about the query.</summary>
public enum QueryNoticeCode
{
    /// <summary>The query was shortened to the configured limit.</summary>
    Truncated,

    /// <summary>The query was empty.</summary>
    EmptyQuery,

    /// <summary>The query contained only stop words.</summary>
    StopWordsOnly,

    /// <summary>The query contains unrecognized syntax.</summary>
    UnknownSyntax,

    /// <summary>A spelling correction was added to the query.</summary>
    TypoCorrected
}
