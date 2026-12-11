using System.Net;

namespace DotnetIdempotencyKeys.Tests;

public class ExpiryOverflowTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static TheoryData<string> StoreKinds => new() { "InMemory", "Sqlite" };

    private static SqliteIdempotencyStore? CreateStore(string kind, out IIdempotencyStore store)
    {
        if (kind == "Sqlite")
        {
            var sqlite = new SqliteIdempotencyStore("Data Source=:memory:");
            store = sqlite;
            return sqlite;
        }

        store = new InMemoryIdempotencyStore();
        return null;
    }

    private static CachedResponse Response() => new(
        201,
        new Dictionary<string, string[]> { ["Content-Type"] = ["application/json"] },
        [1, 2, 3]);

    [Fact]
    public void Add_Saturates_AtMaxValue()
    {
        Assert.Equal(DateTimeOffset.MaxValue, ExpiryMath.Add(Start, TimeSpan.MaxValue));
        Assert.Equal(DateTimeOffset.MaxValue, ExpiryMath.Add(DateTimeOffset.MaxValue, TimeSpan.FromDays(1)));
    }

    [Fact]
    public void Add_NormalCase_Equals_Plus()
    {
        var span = TimeSpan.FromMinutes(10);

        Assert.Equal(Start + span, ExpiryMath.Add(Start, span));
    }

    [Fact]
    public void MaxValue_RoundTripsThroughUnixMilliseconds()
    {
        var milliseconds = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

        var restored = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);

        Assert.Equal(milliseconds, restored.ToUnixTimeMilliseconds());
        Assert.True(restored > Start.AddDays(365 * 1000));
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryBegin_HugeLockTimeout_StartsAndStaysInProgress(string kind)
    {
        using var owned = CreateStore(kind, out var store);

        var first = await store.TryBeginAsync("k", "fp", Start, TimeSpan.MaxValue);
        var second = await store.TryBeginAsync("k", "fp", Start.AddMinutes(5), TimeSpan.MaxValue);

        Assert.Equal(BeginOutcome.Started, first.Outcome);
        Assert.Equal(BeginOutcome.InProgress, second.Outcome);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task Complete_HugeExpiry_ReplaysAfterTenYears(string kind)
    {
        using var owned = CreateStore(kind, out var store);
        await store.TryBeginAsync("k", "fp", Start, TimeSpan.FromMinutes(1));
        await store.CompleteAsync("k", Response(), ExpiryMath.Add(Start, TimeSpan.MaxValue));

        var later = await store.TryBeginAsync("k", "fp", Start.AddDays(3650), TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.Completed, later.Outcome);
    }

    [Fact]
    public async Task Ttl_MaxValue_FirstRequestSucceedsAndRetryReplays()
    {
        // Options validation caps Ttl at 3650 days, so TimeSpan.MaxValue cannot be configured. Starting the clock
        // one day before DateTimeOffset.MaxValue makes the longest valid Ttl overflow the same way.
        var clock = new ManualClock(DateTimeOffset.MaxValue.AddDays(-1));
        using var factory = TestFactory.WithClock(clock, o => o.Ttl = TimeSpan.FromDays(3650));
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/orders", "k1"));
        var retry = await client.SendAsync(Http.Post("/orders", "k1"));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal(1, factory.Effects.Get("orders"));
    }
}
