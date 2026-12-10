using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SmartFileSearch.Core.Documents;

namespace SmartFileSearch.Infrastructure.Storage;

/// <summary>Persists document records and migrates the local SQLite database.</summary>
public sealed class SqliteDocumentRegistry(StoragePaths paths) : IDisposable
{
    private const int SchemaVersion = 1;
    private const string RecordColumns = """
        document_id, file_path, file_name, size_bytes, last_write_utc, content_sha256,
        format, metadata, index_state, index_schema_version, analyzer_version, indexed_at_utc, stats
        """;
    private readonly SemaphoreSlim _initialization = new(1);
    private readonly string _databasePath = paths.DatabasePath;
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = paths.DatabasePath,
        Pooling = false
    }.ToString();
    private volatile bool _initialized;

    public Task<DocumentRecord?> GetAsync(Guid documentId, CancellationToken cancellationToken) =>
        FindAsync("WHERE document_id = $value", documentId.ToString("D"), cancellationToken);

    public Task<DocumentRecord?> FindByPathAsync(string filePath, CancellationToken cancellationToken) =>
        FindAsync("WHERE path_key = $value", PathKey(filePath), cancellationToken);

    public Task<DocumentRecord?> FindByHashAsync(string hash, CancellationToken cancellationToken) =>
        FindAsync("WHERE content_sha256 = $value ORDER BY index_state != $ready, indexed_at_utc DESC, document_id LIMIT 1",
            hash, cancellationToken);

    public async Task<ImmutableArray<DocumentRecord>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {RecordColumns} FROM documents ORDER BY file_path, document_id;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var documents = ImmutableArray.CreateBuilder<DocumentRecord>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            documents.Add(ReadRecord(reader));
        }

        return documents.ToImmutable();
    }

    /// <summary>Inserts or replaces a record if its prior state and path ownership still match.</summary>
    public async Task<bool> TrySaveAsync(
        DocumentRecord document, DocumentRecord? expected, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        DocumentRecord? actual = await FindAsync(connection, transaction, "WHERE document_id = $value",
            document.DocumentId.ToString("D"), cancellationToken).ConfigureAwait(false);
        if (actual != expected)
        {
            return false;
        }

        DocumentRecord? owner = await FindAsync(connection, transaction, "WHERE path_key = $value",
            PathKey(document.FilePath), cancellationToken).ConfigureAwait(false);
        if (owner is not null && owner.DocumentId != document.DocumentId)
        {
            return false;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            INSERT INTO documents ({RecordColumns}, path_key)
            VALUES ($id, $path, $name, $size, $last_write, $sha256, $format, $metadata,
                $state, $schema, $analyzer, $indexed_at, $stats, $path_key)
            ON CONFLICT (document_id) DO UPDATE SET
                file_path = excluded.file_path, path_key = excluded.path_key, file_name = excluded.file_name,
                size_bytes = excluded.size_bytes, last_write_utc = excluded.last_write_utc,
                content_sha256 = excluded.content_sha256, format = excluded.format, metadata = excluded.metadata,
                index_state = excluded.index_state, index_schema_version = excluded.index_schema_version,
                analyzer_version = excluded.analyzer_version, indexed_at_utc = excluded.indexed_at_utc, stats = excluded.stats;
            """;
        command.Parameters.AddWithValue("$id", document.DocumentId.ToString("D"));
        command.Parameters.AddWithValue("$path", document.FilePath);
        command.Parameters.AddWithValue("$path_key", PathKey(document.FilePath));
        command.Parameters.AddWithValue("$name", document.FileName);
        command.Parameters.AddWithValue("$size", document.SizeBytes);
        command.Parameters.AddWithValue("$last_write", Timestamp(document.LastWriteUtc));
        command.Parameters.AddWithValue("$sha256", document.ContentSha256);
        command.Parameters.AddWithValue("$format", (int)document.Format);
        command.Parameters.AddWithValue("$metadata", JsonSerializer.Serialize(document.Metadata));
        command.Parameters.AddWithValue("$state", (int)document.IndexState);
        command.Parameters.AddWithValue("$schema", document.IndexSchemaVersion);
        command.Parameters.AddWithValue("$analyzer", document.AnalyzerVersion);
        command.Parameters.AddWithValue("$indexed_at", document.IndexedAtUtc is { } indexedAt ? Timestamp(indexedAt) : DBNull.Value);
        command.Parameters.AddWithValue("$stats", document.Stats is { } stats ? JsonSerializer.Serialize(stats) : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task DeleteAsync(Guid documentId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM documents WHERE document_id = $id;";
        command.Parameters.AddWithValue("$id", documentId.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> NeedsIndexRecoveryAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM pending_index_recovery);";
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! != 0;
    }

    public async Task CompleteIndexRecoveryAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM pending_index_recovery;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _initialization.Dispose();

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_initialized)
        {
            await _initialization.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_initialized)
                {
                    await InitializeAsync(cancellationToken).ConfigureAwait(false);
                    _initialized = true;
                }
            }
            finally
            {
                _initialization.Release();
            }
        }

        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        await using var initializationLock = await LockInitializationAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await MigrateAsync(recoverIndexes: false, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 11 or 26)
        {
            string damagedPath = _databasePath + ".corrupt-" +
                DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffffffZ", CultureInfo.InvariantCulture);
            foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
            {
                if (File.Exists(_databasePath + suffix))
                {
                    File.Move(_databasePath + suffix, damagedPath + suffix);
                }
            }

            await MigrateAsync(recoverIndexes: true, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<FileStream> LockInitializationAsync(CancellationToken cancellationToken)
    {
        string lockPath = _databasePath + ".init.lock";
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException exception) when ((exception.HResult & 0xffff) is 11 or 32 or 33 or 35)
            {
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task MigrateAsync(bool recoverIndexes, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL;";
        await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        command.CommandText = "PRAGMA quick_check(1);";
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not "ok")
        {
            throw new SqliteException("The document database failed its integrity check.", 11);
        }

        await using var transaction = connection.BeginTransaction(deferred: false);
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        long version = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        if (version > SchemaVersion)
        {
            throw new InvalidDataException($"The document database has an unsupported schema version ({version}).");
        }

        if (version == 0)
        {
            command.CommandText = $"""
                CREATE TABLE documents (
                    document_id TEXT PRIMARY KEY NOT NULL,
                    file_path TEXT NOT NULL,
                    path_key TEXT NOT NULL UNIQUE,
                    file_name TEXT NOT NULL,
                    size_bytes INTEGER NOT NULL,
                    last_write_utc TEXT NOT NULL,
                    content_sha256 TEXT NOT NULL,
                    format INTEGER NOT NULL,
                    metadata TEXT NOT NULL,
                    index_state INTEGER NOT NULL,
                    index_schema_version INTEGER NOT NULL,
                    analyzer_version INTEGER NOT NULL,
                    indexed_at_utc TEXT,
                    stats TEXT
                );
                CREATE INDEX documents_file_path ON documents(file_path);
                CREATE INDEX documents_content_sha256 ON documents(content_sha256);
                CREATE TABLE pending_index_recovery (pending INTEGER NOT NULL);
                PRAGMA user_version = {SchemaVersion};
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (recoverIndexes)
        {
            command.CommandText = "INSERT INTO pending_index_recovery (pending) VALUES (1);";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<DocumentRecord?> FindAsync(string condition, string value, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await FindAsync(connection, null, condition, value, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<DocumentRecord?> FindAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string condition, string value,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {RecordColumns} FROM documents {condition};";
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$ready", (int)IndexState.Ready);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRecord(reader) : null;
    }

    private static DocumentRecord ReadRecord(SqliteDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetInt64(3),
        DateTimeOffset.ParseExact(reader.GetString(4), "O", CultureInfo.InvariantCulture),
        reader.GetString(5),
        (DocumentFormat)reader.GetInt32(6),
        JsonSerializer.Deserialize<DocumentMetadata>(reader.GetString(7)) ?? throw new InvalidDataException("Missing document metadata."),
        (IndexState)reader.GetInt32(8),
        reader.GetInt32(9),
        reader.GetInt32(10),
        reader.IsDBNull(11) ? null : DateTimeOffset.ParseExact(reader.GetString(11), "O", CultureInfo.InvariantCulture),
        reader.IsDBNull(12) ? null : JsonSerializer.Deserialize<IndexStats>(reader.GetString(12)));

    private static string PathKey(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;

    private static string Timestamp(DateTimeOffset timestamp) => timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
