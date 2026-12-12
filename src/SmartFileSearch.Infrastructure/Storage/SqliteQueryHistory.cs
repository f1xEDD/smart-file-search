using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using SmartFileSearch.Core.History;
using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Infrastructure.Storage;

public sealed class SqliteQueryHistory(SqliteDocumentRegistry registry) : IQueryHistory
{
    private const int Capacity = 500;

    public Task AddAsync(QueryHistoryItem item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Task.Run(() => AddCoreAsync(item, cancellationToken), cancellationToken);
    }

    private async Task AddCoreAsync(QueryHistoryItem item, CancellationToken cancellationToken)
    {
        string query = item.Query.Trim();
        string normalized = string.Join(' ', query.Normalize(NormalizationForm.FormC)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
        string? documentId = item.DocumentId?.ToString("D");

        await using var lease = await registry.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = lease.Connection.BeginTransaction(deferred: false);
        await using var command = lease.Connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE query_history SET timestamp_utc = $timestamp
            WHERE id = (SELECT id FROM query_history ORDER BY timestamp_utc DESC, id DESC LIMIT 1)
                AND normalized_query = $normalized AND mode = $mode AND document_id IS $document;
            """;
        command.Parameters.AddWithValue("$timestamp", SqliteDocumentRegistry.Timestamp(item.TimestampUtc));
        command.Parameters.AddWithValue("$normalized", normalized);
        command.Parameters.AddWithValue("$mode", (int)item.Mode);
        command.Parameters.AddWithValue("$document", (object?)documentId ?? DBNull.Value);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
        {
            command.CommandText = """
                INSERT INTO query_history (query, normalized_query, mode, document_id, timestamp_utc)
                VALUES ($query, $normalized, $mode, $document, $timestamp);
                """;
            command.Parameters.AddWithValue("$query", query);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            command.Parameters.Clear();
            command.CommandText = """
                DELETE FROM query_history WHERE id IN (
                    SELECT id FROM query_history ORDER BY timestamp_utc DESC, id DESC LIMIT -1 OFFSET $capacity
                );
                """;
            command.Parameters.AddWithValue("$capacity", Capacity);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<ImmutableArray<QueryHistoryItem>> ListAsync(CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            await using var lease = await registry.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = lease.Connection.CreateCommand();
            command.CommandText = """
                SELECT query, mode, document_id, timestamp_utc FROM query_history ORDER BY timestamp_utc DESC, id DESC;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var items = ImmutableArray.CreateBuilder<QueryHistoryItem>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                items.Add(new QueryHistoryItem(reader.GetString(0), (SearchMode)reader.GetInt32(1),
                    reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)),
                    DateTimeOffset.ParseExact(reader.GetString(3), "O", CultureInfo.InvariantCulture)));
            }

            return items.ToImmutable();
        }, cancellationToken);

    public Task ClearAsync(CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            await using var lease = await registry.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = lease.Connection.CreateCommand();
            cancellationToken.ThrowIfCancellationRequested();
            // Once deletion starts, finish reclaiming pages and truncating the WAL.
            command.CommandText = "PRAGMA secure_delete = ON; DELETE FROM query_history; VACUUM;";
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            const int attempts = 5;
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                await using (var checkpoint = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    if (await checkpoint.ReadAsync(CancellationToken.None).ConfigureAwait(false) && checkpoint.GetInt32(0) == 0)
                    {
                        return;
                    }
                }

                if (attempt < attempts)
                {
                    await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
                }
            }

            Trace.TraceWarning("Query history was cleared, but the write-ahead log could not be truncated because the database is in use.");
        }, cancellationToken);
}
