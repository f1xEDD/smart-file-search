using System.Collections.Immutable;

namespace SmartFileSearch.Core.Search;

/// <summary>A localizable notice raised during query processing.</summary>
/// <param name="Code">The code used to select a localized notice.</param>
/// <param name="Args">Positional arguments for the localized notice.</param>
public sealed record QueryNotice(QueryNoticeCode Code, ImmutableArray<string> Args)
{
    /// <summary>Positional arguments for the localized notice.</summary>
    public ImmutableArray<string> Args
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = Args.IsDefault ? [] : Args;
}
