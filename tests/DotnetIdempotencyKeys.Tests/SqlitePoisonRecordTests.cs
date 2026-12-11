using Microsoft.Data.Sqlite;

namespace DotnetIdempotencyKeys.Tests;

public sealed class SqlitePoisonRecordTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"idem-poison-{Guid.NewGuid():N}.db");

    private string ConnectionString => $"Data Source={_path}";

    [Fact]
    public async Task NullHeaders_CompletedRow_IsReclaimed()
    {
        await InsertRawRowAsync("k", status: 1, statusCode: 200, headers: null, body: null);

        using var store = new SqliteIdempotencyStore(ConnectionString);
        var result = await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.Started, result.Outcome);
    }

    [Fact]
    public async Task InvalidJsonHeaders_IsReclaimed()
    {
        await InsertRawRowAsync("k", status: 1, statusCode: 200, headers: "not json", body: null);

        using var store = new SqliteIdempotencyStore(ConnectionString);
        var result = await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.Started, result.Outcome);
    }

    [Fact]
    public async Task NullStatusCode_CompletedRow_IsReclaimed()
    {
        await InsertRawRowAsync("k", status: 1, statusCode: null, headers: "{}", body: null);

        using var store = new SqliteIdempotencyStore(ConnectionString);
        var result = await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.Started, result.Outcome);
    }

    [Fact]
    public async Task GetAsync_CorruptRow_ReturnsNull()
    {
        await InsertRawRowAsync("k", status: 1, statusCode: 200, headers: "not json", body: null);

        using var store = new SqliteIdempotencyStore(ConnectionString);
        var record = await store.GetAsync("k");

        Assert.Null(record);
    }

    [Fact]
    public async Task ValidRow_StillReplays()
    {
        using var store = new SqliteIdempotencyStore(ConnectionString);
        var headers = new Dictionary<string, string[]> { ["X-Trace"] = ["abc"] };
        await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));
        await store.CompleteAsync("k", new CachedResponse(201, headers, [1, 2, 3]), Now.AddHours(1));

        var result = await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.Completed, result.Outcome);
        Assert.NotNull(result.Existing?.Response);
        Assert.Equal(201, result.Existing!.Response!.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, result.Existing.Response.Body);
    }

    /// <summary>Creates the schema through the store, then writes a row directly so it can be malformed.</summary>
    private async Task InsertRawRowAsync(string key, int status, int? statusCode, string? headers, byte[]? body)
    {
        using (var store = new SqliteIdempotencyStore(ConnectionString))
        {
            await store.RemoveExpiredAsync(Now);
        }

        using var conn = new SqliteConnection(ConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO idempotency_keys (key, fingerprint, status, created_at, expires_at, status_code, headers, body)
            VALUES ($key, 'fp', $status, 0, 9999999999999, $code, $headers, $body)
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$code", (object?)statusCode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$headers", (object?)headers ?? DBNull.Value);
        cmd.Parameters.Add("$body", SqliteType.Blob).Value = (object?)body ?? DBNull.Value;
        await cmd.ExecuteNonQueryAsync();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }
}
