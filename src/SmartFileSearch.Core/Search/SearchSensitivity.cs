namespace SmartFileSearch.Core.Search;

/// <summary>Selects the minimum concept coverage for a result.</summary>
public enum SearchSensitivity
{
    /// <summary>Uses the lowest coverage threshold.</summary>
    Low,

    /// <summary>Uses the intermediate coverage threshold.</summary>
    Medium,

    /// <summary>Uses the highest coverage threshold.</summary>
    High
}
