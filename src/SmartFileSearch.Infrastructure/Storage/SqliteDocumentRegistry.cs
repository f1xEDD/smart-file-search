using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SmartFileSearch.Core.Documents;

namespace SmartFileSearch.Infrastructure.Storage;

/// <summary>Persists document records and migrates the local SQLite database.</summary>
public sealed class SqliteDocumentRegistry(StoragePaths paths) : IDisposable
{
    private const int SchemaVersion = 2;
    private const string RecordColumns = """
        document_id, file_path, file_name, size_bytes, last_write_utc, content_sha256,
        format, metadata, index_state, index_schema_version, analyzer_version, indexed_at_utc, stats
        """;
    private readonly SemaphoreSlim _initialization = new(1);
    private readonly string _databasePath = paths.DatabasePath;
    private readonly string _databaseUseLockPath = paths.DatabasePath + ".use.lock";
    private readonly string _indexesDirectory = paths.IndexesDirectory;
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

    public Task<ImmutableArray<DocumentRecord>> FindByHashAsync(string hash, CancellationToken cancellationToken) =>
        ReadDocumentsAsync("WHERE content_sha256 = $hash ORDER BY index_state != $ready, indexed_at_utc DESC, document_id",
            hash, cancellationToken);

    public Task<ImmutableArray<DocumentRecord>> ListAsync(CancellationToken cancellationToken) =>
        ReadDocumentsAsync("ORDER BY file_path, document_id", null, cancellationToken);

    private async Task<ImmutableArray<DocumentRecord>> ReadDocumentsAsync(
        string condition, string? hash, CancellationToken cancellationToken)
    {
        await using var lease = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {RecordColumns} FROM documents {condition};";
        if (hash is not null)
        {
            command.Parameters.AddWithValue("$hash", hash);
            command.Parameters.AddWithValue("$ready", (int)IndexState.Ready);
        }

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
        await using var lease = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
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

        await SaveAsync(connection, transaction, document, PathKey(document.FilePath), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Recovers a commit while preserving the original path when another row already owns it.</summary>
    public async Task RestoreAsync(DocumentRecord document, CancellationToken cancellationToken)
    {
        await using var lease = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var transaction = connection.BeginTransaction(deferred: false);
        if (await FindAsync(connection, transaction, "WHERE document_id = $value", document.DocumentId.ToString("D"),
                cancellationToken).ConfigureAwait(false) is not null)
        {
            return;
        }

        string pathKey = PathKey(document.FilePath);
        var owner = await FindAsync(connection, transaction, "WHERE path_key = $value", pathKey, cancellationToken)
            .ConfigureAwait(false);
        if (owner is not null)
        {
            document = document with { IndexState = IndexState.Stale };
            // Regular path keys are absolute. This key preserves the row without claiming the occupied path.
            pathKey = $"recovered:{document.DocumentId:D}";
        }

        await SaveAsync(connection, transaction, document, pathKey, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (owner is not null)
        {
            Trace.TraceWarning("Recovered index {0:D} as stale: path '{1}' is owned by document {2:D}.",
                document.DocumentId, document.FilePath, owner.DocumentId);
        }
    }

    private static async Task SaveAsync(SqliteConnection connection, SqliteTransaction transaction,
        DocumentRecord document, string pathKey, CancellationToken cancellationToken)
    {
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
        command.Parameters.AddWithValue("$path_key", pathKey);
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
    }

    public async Task DeleteAsync(Guid documentId, CancellationToken cancellationToken)
    {
        await using var lease = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM documents WHERE document_id = $id;";
        command.Parameters.AddWithValue("$id", documentId.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> NeedsIndexRecoveryAsync(CancellationToken cancellationToken)
    {
        await using var lease = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM pending_index_recovery);";
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! != 0;
    }

    public async Task CompleteIndexRecoveryAsync(CancellationToken cancellationToken)
    {
        await using var lease = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM pending_index_recovery;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _initialization.Dispose();

    internal async Task<RegistryConnection> OpenAsync(CancellationToken cancellationToken)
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

        var useLock = OpenDatabaseUseLock(FileShare.ReadWrite);
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return new RegistryConnection(connection, useLock);
        }
        catch
        {
            using (useLock)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        await using var initializationLock = await LockInitializationAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var useLock = OpenDatabaseUseLock(FileShare.ReadWrite);
            await MigrateAsync(recoverIndexes: false, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6)
        {
            throw new DocumentDatabaseInUseException(_databasePath, exception);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 11 or 26)
        {
            using var useLock = OpenDatabaseUseLock(FileShare.None);
            ArchiveDamagedDatabase();
            await MigrateAsync(recoverIndexes: true, cancellationToken).ConfigureAwait(false);
        }
    }

    private FileStream OpenDatabaseUseLock(FileShare share)
    {
        try
        {
            return File.Open(_databaseUseLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, share);
        }
        catch (IOException exception) when (IsSharingViolation(exception))
        {
            throw new DocumentDatabaseInUseException(_databasePath, exception);
        }
    }

    private void ArchiveDamagedDatabase()
    {
        try
        {
            // On Windows the handle excludes other readers/writers but permits our rename.
            // Linux permits renames of open files. Check SQLite's reserved locking byte range there.
            using var database = File.Open(_databasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
            if (OperatingSystem.IsLinux())
            {
                database.Lock(0x40000000, 512);
            }

            string damagedPath = _databasePath + ".corrupt-" +
                DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffffffZ", CultureInfo.InvariantCulture);
            var movedSidecars = new List<string>(3);
            try
            {
                foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
                {
                    if (File.Exists(_databasePath + suffix))
                    {
                        File.Move(_databasePath + suffix, damagedPath + suffix);
                        movedSidecars.Add(suffix);
                    }
                }

                File.Move(_databasePath, damagedPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                foreach (string suffix in movedSidecars)
                {
                    try
                    {
                        File.Move(damagedPath + suffix, _databasePath + suffix);
                    }
                    catch (Exception rollbackFailure) when (rollbackFailure is IOException or UnauthorizedAccessException)
                    {
                        Trace.TraceWarning("Could not restore database sidecar '{0}': {1}",
                            _databasePath + suffix, rollbackFailure.Message);
                    }
                }

                throw;
            }
        }
        catch (IOException exception) when (IsSharingViolation(exception) ||
            (OperatingSystem.IsLinux() && (exception.HResult & 0xffff) == 13))
        {
            throw new DocumentDatabaseInUseException(_databasePath, exception);
        }
    }

    private static bool IsSharingViolation(IOException exception) => (exception.HResult & 0xffff) is 11 or 32 or 33 or 35;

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
            catch (IOException exception) when (IsSharingViolation(exception))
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
            command.CommandText = """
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
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (version < 2)
        {
            command.CommandText = $"""
                CREATE TABLE query_history (
                    id INTEGER PRIMARY KEY,
                    query TEXT NOT NULL,
                    normalized_query TEXT NOT NULL,
                    mode INTEGER NOT NULL,
                    document_id TEXT,
                    timestamp_utc TEXT NOT NULL
                );
                PRAGMA user_version = {SchemaVersion};
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (recoverIndexes || (version == 0 && HasPublishedIndexes()))
        {
            command.CommandText = "INSERT INTO pending_index_recovery (pending) VALUES (1);";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool HasPublishedIndexes() =>
        Directory.Exists(_indexesDirectory) && Directory.EnumerateDirectories(_indexesDirectory)
            .Any(path => Guid.TryParseExact(Path.GetFileName(path), "D", out _) ||
                (Path.GetExtension(path) == ".previous" &&
                 Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out _)));

    private async Task<DocumentRecord?> FindAsync(string condition, string value, CancellationToken cancellationToken)
    {
        await using var lease = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var connection = lease.Connection;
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

    internal sealed class RegistryConnection(SqliteConnection connection, FileStream useLock) : IAsyncDisposable
    {
        public SqliteConnection Connection { get; } = connection;

        public async ValueTask DisposeAsync()
        {
            using (useLock)
            {
                await Connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal static string Timestamp(DateTimeOffset timestamp) => timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
