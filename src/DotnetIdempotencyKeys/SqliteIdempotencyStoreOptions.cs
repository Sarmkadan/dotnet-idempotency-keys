namespace DotnetIdempotencyKeys;

/// <summary>
/// Tuning for <see cref="SqliteIdempotencyStore"/> when several processes share one database file.
/// </summary>
public sealed class SqliteIdempotencyStoreOptions
{
    /// <summary>
    /// Gets or sets how long a connection waits for another process's write lock before failing with SQLITE_BUSY.
    /// Must be between zero and <see cref="int.MaxValue"/> milliseconds; zero fails immediately on contention.
    /// Applied to every connection the store opens.
    /// </summary>
    public TimeSpan BusyTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets or sets whether a file database is switched to write-ahead logging (<c>journal_mode=WAL</c>) when the
    /// schema is ensured, so readers do not block the writer. The mode is persistent in the file. Ignored for
    /// in-memory databases.
    /// </summary>
    public bool UseWriteAheadLog { get; set; } = true;
}
