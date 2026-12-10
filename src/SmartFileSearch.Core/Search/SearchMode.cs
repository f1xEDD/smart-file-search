namespace SmartFileSearch.Core.Search;

/// <summary>Controls which matches qualify for search.</summary>
public enum SearchMode
{
    /// <summary>Allows the full expansion pipeline.</summary>
    Smart,

    /// <summary>Requires every concept and allows morphological matches.</summary>
    Exact
}
