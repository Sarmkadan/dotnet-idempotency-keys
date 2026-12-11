using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DotnetIdempotencyKeys;

/// <summary>
/// <see cref="IIdempotencyStore"/> backed by SQLite through ADO.NET. The schema is created on first use.
/// </summary>
public sealed class SqliteIdempotencyStore : IIdempotencyStore, IDisposable
{
    private readonly string _connectionString;
    private readonly string _tableName;
    private readonly string _table;
    private readonly string _index;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SqliteConnection? _keepAlive;
    private readonly int _busyTimeoutMs;
    private readonly bool _useWriteAheadLog;
    private bool _initialized;

    /// <summary>Creates a store for the given connection string.</summary>
    /// <param name="connectionString">A Microsoft.Data.Sqlite connection string.</param>
    /// <param name="tableName">Table name: 1 to 128 ASCII letters, digits or underscores, not starting with "sqlite_" (case-insensitive). SQL keywords and leading digits are accepted.</param>
    public SqliteIdempotencyStore(string connectionString, string tableName = "idempotency_keys")
        : this(connectionString, tableName, new SqliteIdempotencyStoreOptions())
    {
    }

    /// <summary>Creates a store with explicit busy-timeout and journal-mode settings.</summary>
    /// <param name="connectionString">A Microsoft.Data.Sqlite connection string.</param>
    /// <param name="tableName">Table name, validated as in the other constructor.</param>
    /// <param name="options">Busy timeout and write-ahead-logging settings.</param>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="SqliteIdempotencyStoreOptions.BusyTimeout"/> is negative or exceeds <see cref="int.MaxValue"/> milliseconds.</exception>
    public SqliteIdempotencyStore(string connectionString, string tableName, SqliteIdempotencyStoreOptions options)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrEmpty(tableName)
            || tableName.Length > 128
            || tableName.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)
            || !tableName.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            throw new ArgumentException("Table name must be 1 to 128 ASCII letters, digits or underscores and must not start with 'sqlite_'.", nameof(tableName));
        }

        if (options.BusyTimeout < TimeSpan.Zero || options.BusyTimeout > TimeSpan.FromMilliseconds(int.MaxValue))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.BusyTimeout, "BusyTimeout must be between zero and int.MaxValue milliseconds.");
        }

        _connectionString = connectionString;
        _tableName = tableName;
        // Quoted so that keywords (e.g. "order") and leading digits are valid identifiers; the character check above keeps quoting injection-safe.
        _table = $"\"{tableName}\"";
        _index = $"\"ix_{tableName}_expires_at\"";
        _busyTimeoutMs = (int)options.BusyTimeout.TotalMilliseconds;

        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (builder.Mode == SqliteOpenMode.Memory
            || string.Equals(builder.DataSource, ":memory:", StringComparison.Ordinal)
            || builder.DataSource.Contains("mode=memory", StringComparison.OrdinalIgnoreCase))
        {
            // An in-memory database lives only as long as its connection, so one shared connection is used.
            // It is never shared with another process, so there is no lock contention to time out and WAL does not apply.
            _keepAlive = new SqliteConnection(connectionString);
            _keepAlive.Open();
        }
        else
        {
            _useWriteAheadLog = options.UseWriteAheadLog;
        }
    }

    /// <inheritdoc />
    public async Task<BeginResult> TryBeginAsync(string key, string fingerprint, DateTimeOffset now, TimeSpan lockTimeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(fingerprint);
        return await WithConnectionAsync(async conn =>
        {
            var lockToken = Guid.NewGuid().ToString("N");
            // BEGIN IMMEDIATE takes the write lock up front, so a competing process is waited for by the busy timeout
            // instead of making a deferred read-then-write upgrade fail with SQLITE_BUSY.
            await using var tx = conn.BeginTransaction(deferred: false);

            async Task<int> ClaimAsync()
            {
                await using var insert = conn.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = $"""
                    INSERT INTO {_table} (key, fingerprint, status, created_at, expires_at, status_code, headers, body, lock_token)
                    VALUES ($key, $fp, 0, $now, $exp, NULL, NULL, NULL, $token)
                    ON CONFLICT(key) DO UPDATE SET
                        fingerprint = excluded.fingerprint, status = 0, created_at = excluded.created_at,
                        expires_at = excluded.expires_at, status_code = NULL, headers = NULL, body = NULL, lock_token = excluded.lock_token
                    WHERE {_table}.expires_at <= $now
                    """;
                insert.Parameters.AddWithValue("$key", key);
                insert.Parameters.AddWithValue("$fp", fingerprint);
                insert.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
                insert.Parameters.AddWithValue("$exp", ExpiryMath.Add(now, lockTimeout).ToUnixTimeMilliseconds());
                insert.Parameters.AddWithValue("$token", lockToken);
                return await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            if (await ClaimAsync() > 0)
            {
                await tx.CommitAsync(cancellationToken);
                return new BeginResult(BeginOutcome.Started, null, lockToken);
            }

            var existing = await ReadAsync(conn, tx, key, cancellationToken)
                ?? throw new InvalidOperationException($"Idempotency record '{key}' vanished during claim.");
            if (existing.Corrupt)
            {
                // A damaged completed row can never be replayed, so it is treated as expired: removed and re-claimed in this transaction.
                await using var delete = conn.CreateCommand();
                delete.Transaction = tx;
                delete.CommandText = $"DELETE FROM {_table} WHERE key = $key";
                delete.Parameters.AddWithValue("$key", key);
                await delete.ExecuteNonQueryAsync(cancellationToken);
                if (await ClaimAsync() <= 0)
                {
                    throw new InvalidOperationException($"Idempotency record '{key}' could not be re-claimed after removing a corrupt row.");
                }

                await tx.CommitAsync(cancellationToken);
                return new BeginResult(BeginOutcome.Started, null, lockToken);
            }

            await tx.CommitAsync(cancellationToken);
            return StoreLogic.Classify(existing.Record!, fingerprint);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task CompleteAsync(string key, CachedResponse response, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
        => CompleteAsync(key, response, expiresAt, null, cancellationToken);

    /// <inheritdoc />
    public Task CompleteAsync(string key, CachedResponse response, DateTimeOffset expiresAt, string? lockToken, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        return WithConnectionAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                UPDATE {_table} SET status = 1, expires_at = $exp, status_code = $code, headers = $headers, body = $body
                WHERE key = $key AND status = 0{OwnerClause(lockToken)}
                """;
            cmd.Parameters.AddWithValue("$key", key);
            AddOwnerParameter(cmd, lockToken);
            cmd.Parameters.AddWithValue("$exp", expiresAt.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$code", response.StatusCode);
            cmd.Parameters.AddWithValue("$headers", JsonSerializer.Serialize(response.Headers));
            cmd.Parameters.Add("$body", SqliteType.Blob).Value = response.Body;
            return await cmd.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
        => ReleaseAsync(key, null, cancellationToken);

    /// <inheritdoc />
    public Task ReleaseAsync(string key, string? lockToken, CancellationToken cancellationToken = default)
    {
        return WithConnectionAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM {_table} WHERE key = $key AND status = 0{OwnerClause(lockToken)}";
            cmd.Parameters.AddWithValue("$key", key);
            AddOwnerParameter(cmd, lockToken);
            return await cmd.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IdempotencyRecord?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        return WithConnectionAsync(async conn =>
        {
            var result = await ReadAsync(conn, null, key, cancellationToken);
            return result is { Corrupt: false } ? result.Record : null;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<int> RemoveExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        return WithConnectionAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM {_table} WHERE expires_at <= $now";
            cmd.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
            return await cmd.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _keepAlive?.Dispose();
        _gate.Dispose();
    }

    private async Task<T> WithConnectionAsync<T>(Func<SqliteConnection, Task<T>> action, CancellationToken cancellationToken)
    {
        // Serialising access within the process avoids SQLITE_BUSY churn; atomicity across processes
        // comes from the single-statement conditional upsert inside a transaction.
        await _gate.WaitAsync(cancellationToken);
        try
        {
            SqliteConnection? owned = null;
            var conn = _keepAlive;
            if (conn is null)
            {
                owned = new SqliteConnection(_connectionString);
                await owned.OpenAsync(cancellationToken);
                // busy_timeout is per connection, and a file-database store opens a new connection for each call.
                await using (var pragma = owned.CreateCommand())
                {
                    pragma.CommandText = $"PRAGMA busy_timeout = {_busyTimeoutMs}";
                    await pragma.ExecuteNonQueryAsync(cancellationToken);
                }

                conn = owned;
            }

            await using var ownedScope = owned;
            if (!_initialized)
            {
                await EnsureSchemaAsync(conn, cancellationToken);
                _initialized = true;
            }

            return await action(conn);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string OwnerClause(string? lockToken) => lockToken is null ? string.Empty : " AND lock_token = $token";

    private static void AddOwnerParameter(SqliteCommand cmd, string? lockToken)
    {
        if (lockToken is not null)
        {
            cmd.Parameters.AddWithValue("$token", lockToken);
        }
    }

    private async Task EnsureSchemaAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        if (_useWriteAheadLog)
        {
            // Switching the journal mode needs an exclusive lock, so this runs after busy_timeout is set on the connection.
            await using var wal = conn.CreateCommand();
            wal.CommandText = "PRAGMA journal_mode = WAL";
            await wal.ExecuteScalarAsync(cancellationToken);
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {_table} (
                key TEXT NOT NULL PRIMARY KEY,
                fingerprint TEXT NOT NULL,
                status INTEGER NOT NULL,
                created_at INTEGER NOT NULL,
                expires_at INTEGER NOT NULL,
                status_code INTEGER NULL,
                headers TEXT NULL,
                body BLOB NULL,
                lock_token TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS {_index} ON {_table} (expires_at);
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        // Databases created by earlier versions have no lock_token column.
        await using var check = conn.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name = 'lock_token'";
        check.Parameters.AddWithValue("$table", _tableName);
        if ((long)(await check.ExecuteScalarAsync(cancellationToken))! == 0)
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE {_table} ADD COLUMN lock_token TEXT NULL";
            await alter.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>Outcome of reading a row: a record, or <see cref="Corrupt"/> when a completed row cannot be rebuilt.</summary>
    private sealed record ReadResult(IdempotencyRecord? Record, bool Corrupt);

    private async Task<ReadResult?> ReadAsync(SqliteConnection conn, SqliteTransaction? tx, string key, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT fingerprint, status, created_at, expires_at, status_code, headers, body FROM {_table} WHERE key = $key";
        cmd.Parameters.AddWithValue("$key", key);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var status = (IdempotencyStatus)reader.GetInt32(1);
        CachedResponse? response = null;
        if (status == IdempotencyStatus.Completed)
        {
            response = TryReadCachedResponse(reader);
            if (response is null)
            {
                return new ReadResult(null, Corrupt: true);
            }
        }

        var record = new IdempotencyRecord(
            key,
            reader.GetString(0),
            status,
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)),
            response);
        return new ReadResult(record, Corrupt: false);
    }

    /// <summary>Rebuilds the cached response of a completed row, or returns null when its columns are NULL, not valid JSON, or not the expected types.</summary>
    private static CachedResponse? TryReadCachedResponse(SqliteDataReader reader)
    {
        try
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, string[]>>(reader.GetString(5)) ?? new Dictionary<string, string[]>();
            var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, values) in stored)
            {
                if (values is null)
                {
                    return null;
                }

                headers[name] = values;
            }

            var body = reader.IsDBNull(6) ? [] : (byte[])reader.GetValue(6);
            return new CachedResponse(reader.GetInt32(4), headers, body);
        }
        catch (Exception ex) when (ex is JsonException or InvalidCastException or InvalidOperationException)
        {
            return null;
        }
    }
}
