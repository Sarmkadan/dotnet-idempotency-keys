using Microsoft.Data.Sqlite;

namespace DotnetIdempotencyKeys.Tests;

public sealed class SqliteConcurrencyTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"idem-{Guid.NewGuid():N}.db");

    private string ConnectionString => $"Data Source={_path}";

    [Fact]
    public async Task TwoStoreInstances_SameFile_ParallelSameKey_ExactlyOneStarts()
    {
        using var first = new SqliteIdempotencyStore(ConnectionString);
        using var second = new SqliteIdempotencyStore(ConnectionString);
        var stores = new[] { first, second };

        var results = await Task.WhenAll(Enumerable.Range(0, 64)
            .Select(i => stores[i % 2].TryBeginAsync("same-key", "fp", Now, TimeSpan.FromMinutes(1))));

        Assert.Equal(1, results.Count(r => r.Outcome == BeginOutcome.Started));
        Assert.Equal(63, results.Count(r => r.Outcome == BeginOutcome.InProgress));
    }

    [Fact]
    public async Task ManyStoreInstances_Pooling0_ParallelSameKey_ExactlyOneStarts()
    {
        // Each store has its own in-process gate, so this exercises only cross-connection SQLite locking.
        var connectionString = $"Data Source={_path};Pooling=False";
        var stores = Enumerable.Range(0, 8).Select(_ => new SqliteIdempotencyStore(connectionString)).ToArray();
        try
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 64)
                .Select(i => stores[i % stores.Length].TryBeginAsync("same-key", "fp", Now, TimeSpan.FromMinutes(1))));

            Assert.Equal(1, results.Count(r => r.Outcome == BeginOutcome.Started));
            Assert.Equal(63, results.Count(r => r.Outcome == BeginOutcome.InProgress));
        }
        finally
        {
            foreach (var store in stores)
            {
                store.Dispose();
            }
        }
    }

    [Fact]
    public async Task TwoStoreInstances_ManyKeys_NoBusyErrors()
    {
        using var first = new SqliteIdempotencyStore(ConnectionString);
        using var second = new SqliteIdempotencyStore(ConnectionString);
        var stores = new[] { first, second };

        var results = await Task.WhenAll(Enumerable.Range(0, 200)
            .Select(i => stores[i % 2].TryBeginAsync($"key-{i}", "fp", Now, TimeSpan.FromMinutes(1))));

        Assert.All(results, r => Assert.Equal(BeginOutcome.Started, r.Outcome));
    }

    [Fact]
    public async Task WalEnabledForFileDatabase()
    {
        using (var store = new SqliteIdempotencyStore(ConnectionString))
        {
            await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));
        }

        using var raw = new SqliteConnection(ConnectionString);
        raw.Open();
        using var cmd = raw.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", (string)cmd.ExecuteScalar()!);
    }

    [Fact]
    public async Task InMemoryDatabase_IgnoresWalSetting()
    {
        using var store = new SqliteIdempotencyStore(
            "Data Source=:memory:",
            "idempotency_keys",
            new SqliteIdempotencyStoreOptions { UseWriteAheadLog = true });

        var result = await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.Started, result.Outcome);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }
}
