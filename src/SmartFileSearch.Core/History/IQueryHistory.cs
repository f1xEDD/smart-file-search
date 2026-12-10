using System.Collections.Immutable;

namespace SmartFileSearch.Core.History;

/// <summary>Persists and retrieves local query history.</summary>
public interface IQueryHistory
{
    /// <summary>Records a submitted query.</summary>
    Task AddAsync(QueryHistoryItem item, CancellationToken cancellationToken);

    /// <summary>Returns recorded queries in reverse chronological order.</summary>
    Task<ImmutableArray<QueryHistoryItem>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Removes all recorded queries.</summary>
    Task ClearAsync(CancellationToken cancellationToken);
}
