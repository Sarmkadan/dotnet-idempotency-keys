using System.Net;
using DotnetIdempotencyKeys.TestApp;
using Microsoft.Data.Sqlite;

namespace DotnetIdempotencyKeys.Tests;

public sealed class LockOwnershipTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(1);

    public static TheoryData<string> Stores => new() { "InMemory", "Sqlite" };

    private static CachedResponse Response(string text) => new(
        200,
        new Dictionary<string, string[]> { ["Content-Type"] = ["application/json"] },
        System.Text.Encoding.UTF8.GetBytes(text));

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task StaleOwner_CompleteAfterTakeover_IsIgnored(string kind)
    {
        using var sqlite = kind == "Sqlite" ? new SqliteIdempotencyStore("Data Source=:memory:") : null;
        IIdempotencyStore store = (IIdempotencyStore?)sqlite ?? new InMemoryIdempotencyStore();
        var first = await store.TryBeginAsync("k", "fp", Start, LockTimeout);
        var second = await store.TryBeginAsync("k", "fp", Start.AddMinutes(2), LockTimeout);

        Assert.Equal(BeginOutcome.Started, second.Outcome);
        Assert.NotNull(first.LockToken);
        Assert.NotEqual(first.LockToken, second.LockToken);

        await store.CompleteAsync("k", Response("{\"owner\":\"stale\"}"), Start.AddHours(1), first.LockToken);

        var record = await store.GetAsync("k");
        Assert.Equal(IdempotencyStatus.InProgress, record!.Status);
        Assert.Equal(Start.AddMinutes(2), record.CreatedAt);
        Assert.Equal(Start.AddMinutes(3), record.ExpiresAt);
        Assert.Null(record.Response);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task StaleOwner_ReleaseAfterTakeover_KeepsNewLock(string kind)
    {
        using var sqlite = kind == "Sqlite" ? new SqliteIdempotencyStore("Data Source=:memory:") : null;
        IIdempotencyStore store = (IIdempotencyStore?)sqlite ?? new InMemoryIdempotencyStore();
        var first = await store.TryBeginAsync("k", "fp", Start, LockTimeout);
        await store.TryBeginAsync("k", "fp", Start.AddMinutes(2), LockTimeout);

        await store.ReleaseAsync("k", first.LockToken);

        var record = await store.GetAsync("k");
        Assert.Equal(IdempotencyStatus.InProgress, record!.Status);
        Assert.Equal(Start.AddMinutes(2), record.CreatedAt);
        Assert.Equal(BeginOutcome.InProgress, (await store.TryBeginAsync("k", "fp", Start.AddMinutes(2), LockTimeout)).Outcome);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task CurrentOwner_CompleteAndRelease_Work(string kind)
    {
        using var sqlite = kind == "Sqlite" ? new SqliteIdempotencyStore("Data Source=:memory:") : null;
        IIdempotencyStore store = (IIdempotencyStore?)sqlite ?? new InMemoryIdempotencyStore();
        var completed = await store.TryBeginAsync("done", "fp", Start, LockTimeout);
        var released = await store.TryBeginAsync("retry", "fp", Start, LockTimeout);

        await store.CompleteAsync("done", Response("{\"ok\":true}"), Start.AddHours(1), completed.LockToken);
        await store.ReleaseAsync("retry", released.LockToken);

        var record = await store.GetAsync("done");
        Assert.Equal(IdempotencyStatus.Completed, record!.Status);
        Assert.Equal("{\"ok\":true}", System.Text.Encoding.UTF8.GetString(record.Response!.Body));
        Assert.Null(await store.GetAsync("retry"));
    }

    [Fact]
    public async Task SqliteDatabaseWithoutLockTokenColumn_IsMigrated()
    {
        var path = Path.Combine(Path.GetTempPath(), $"idem-{Guid.NewGuid():N}.db");
        try
        {
            var cs = $"Data Source={path};Pooling=False";
            using (var raw = new SqliteConnection(cs))
            {
                raw.Open();
                using var ddl = raw.CreateCommand();
                ddl.CommandText = "CREATE TABLE idempotency_keys (key TEXT NOT NULL PRIMARY KEY, fingerprint TEXT NOT NULL, status INTEGER NOT NULL, created_at INTEGER NOT NULL, expires_at INTEGER NOT NULL, status_code INTEGER NULL, headers TEXT NULL, body BLOB NULL)";
                ddl.ExecuteNonQuery();
            }

            using var store = new SqliteIdempotencyStore(cs);
            var begin = await store.TryBeginAsync("k", "fp", Start, LockTimeout);
            await store.CompleteAsync("k", Response("{}"), Start.AddHours(1), begin.LockToken);

            Assert.NotNull(begin.LockToken);
            Assert.Equal(IdempotencyStatus.Completed, (await store.GetAsync("k"))!.Status);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Middleware_StaleOwnerFinishesAfterTakeover_DoesNotOverwriteNewOwner()
    {
        var clock = new ManualClock(Start);
        using var factory = TestFactory.WithClock(clock);
        var client = factory.CreateClient();
        var holdA = new Hold();
        var holdB = new Hold();
        factory.Effects.Holds.Enqueue(holdA);
        factory.Effects.Holds.Enqueue(holdB);

        var a = client.SendAsync(Http.Post("/held", "k1"));
        await holdA.Entered.Task;
        clock.Advance(TimeSpan.FromMinutes(2));
        var b = client.SendAsync(Http.Post("/held", "k1"));
        await holdB.Entered.Task;

        holdA.Release.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await a).StatusCode);

        var duringB = await factory.Store.GetAsync("k1");
        Assert.Equal(IdempotencyStatus.InProgress, duringB!.Status);
        Assert.Equal(Start.AddMinutes(2), duringB.CreatedAt);

        holdB.Release.SetResult();
        var responseB = await b;
        Assert.Equal(HttpStatusCode.OK, responseB.StatusCode);
        var stored = await factory.Store.GetAsync("k1");
        Assert.Equal(IdempotencyStatus.Completed, stored!.Status);
        Assert.Equal(await responseB.Content.ReadAsByteArrayAsync(), stored.Response!.Body);
        Assert.Equal(2, factory.Effects.Get("held"));
    }
}
