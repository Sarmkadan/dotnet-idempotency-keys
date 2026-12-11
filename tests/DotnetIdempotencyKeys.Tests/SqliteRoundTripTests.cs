namespace DotnetIdempotencyKeys.Tests;

public sealed class SqliteRoundTripTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly List<SqliteIdempotencyStore> _stores = [];

    private SqliteIdempotencyStore NewStore(string connectionString = "Data Source=:memory:", string tableName = "idempotency_keys")
    {
        var store = new SqliteIdempotencyStore(connectionString, tableName);
        _stores.Add(store);
        return store;
    }

    private static async Task<CachedResponse> CompleteAndReplayAsync(SqliteIdempotencyStore store, string key, CachedResponse response)
    {
        await store.TryBeginAsync(key, "fp", Now, TimeSpan.FromMinutes(1));
        await store.CompleteAsync(key, response, Now.AddHours(1));

        var result = await store.TryBeginAsync(key, "fp", Now, TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.Completed, result.Outcome);
        return result.Existing!.Response!;
    }

    [Fact]
    public async Task EmptyBody_RoundTripsAsEmptyArray()
    {
        var store = NewStore();

        var cached = await CompleteAndReplayAsync(store, "k", new CachedResponse(200, new Dictionary<string, string[]>(), []));

        Assert.NotNull(cached.Body);
        Assert.Empty(cached.Body);
    }

    [Fact]
    public async Task OneMebibyteBody_RoundTripsExactly()
    {
        var body = new byte[1_048_576];
        new Random(7).NextBytes(body);
        var store = NewStore();

        var cached = await CompleteAndReplayAsync(store, "k", new CachedResponse(200, new Dictionary<string, string[]>(), body));

        Assert.Equal(body.Length, cached.Body.Length);
        Assert.True(body.SequenceEqual(cached.Body));
    }

    [Fact]
    public async Task Headers_MultiValueAndUnicode_RoundTrip()
    {
        var headers = new Dictionary<string, string[]>
        {
            ["X-Multi"] = ["a", "b", ""],
            ["X-Text"] = ["Zażółć 日本 \"quoted\" \\ back"],
        };
        var store = NewStore();

        var cached = await CompleteAndReplayAsync(store, "k", new CachedResponse(200, headers, [1]));

        Assert.Equal(2, cached.Headers.Count);
        Assert.Equal(["a", "b", ""], cached.Headers["X-Multi"]);
        Assert.Equal(["Zażółć 日本 \"quoted\" \\ back"], cached.Headers["X-Text"]);
    }

    [Fact]
    public async Task EmptyHeaders_RoundTrip()
    {
        var store = NewStore();

        var cached = await CompleteAndReplayAsync(store, "k", new CachedResponse(200, new Dictionary<string, string[]>(), [1]));

        Assert.Empty(cached.Headers);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(204)]
    [InlineData(422)]
    [InlineData(599)]
    public async Task StatusCode_RoundTrips(int statusCode)
    {
        var store = NewStore();

        var cached = await CompleteAndReplayAsync(store, "k", new CachedResponse(statusCode, new Dictionary<string, string[]>(), [1]));

        Assert.Equal(statusCode, cached.StatusCode);
    }

    public static TheoryData<string> HostileKeys() => new()
    {
        "k'; DROP TABLE idempotency_keys;--",
        "key with spaces",
        "ключ-日本",
        new string('k', 255),
        "a\0b",
    };

    [Theory]
    [MemberData(nameof(HostileKeys))]
    public async Task HostileKeys_AreStoredVerbatim(string key)
    {
        var store = NewStore();
        await store.TryBeginAsync(key, "fp", Now, TimeSpan.FromMinutes(1));
        var other = key[..^1] + (key[^1] == 'x' ? 'y' : 'x');

        var record = await store.GetAsync(key);
        var missing = await store.GetAsync(other);

        Assert.NotNull(record);
        Assert.Equal(key, record.Key);
        Assert.Null(missing);
    }

    [Fact]
    public async Task Timestamps_AreTruncatedToMilliseconds()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(1_234_567);
        var store = NewStore();
        await store.TryBeginAsync("k", "fp", now, TimeSpan.FromSeconds(1));

        var record = await store.GetAsync("k");

        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, 123, TimeSpan.Zero), record!.CreatedAt);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 1, 123, TimeSpan.Zero), record.ExpiresAt);
    }

    [Fact]
    public async Task TwoTables_InSharedMemoryDatabase_AreIsolated()
    {
        var cs = $"Data Source=file:idem-rt-{Guid.NewGuid():N}?mode=memory&cache=shared";
        var a = NewStore(cs, "keys_a");
        var b = NewStore(cs, "keys_b");

        Assert.Equal(BeginOutcome.Started, (await a.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1))).Outcome);
        Assert.Equal(BeginOutcome.Started, (await b.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1))).Outcome);

        Assert.Equal(1, await a.RemoveExpiredAsync(Now.AddDays(1)));
        Assert.NotNull(await b.GetAsync("k"));
    }

    [Fact]
    public async Task TwoStores_SameSharedMemoryDatabaseAndTable_SeeEachOther()
    {
        var cs = $"Data Source=file:idem-rt-{Guid.NewGuid():N}?mode=memory&cache=shared";
        var first = NewStore(cs);
        var second = NewStore(cs);
        await first.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));

        var result = await second.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.InProgress, result.Outcome);
    }

    [Fact]
    public async Task ModeMemoryKeyword_IsTreatedAsInMemory()
    {
        var store = NewStore("Data Source=x;Mode=Memory;Cache=Shared");
        await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));

        var result = await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.InProgress, result.Outcome);
    }

    [Fact]
    public async Task GetAsync_UnknownKey_ReturnsNull()
    {
        var store = NewStore();

        Assert.Null(await store.GetAsync("missing"));
    }

    [Fact]
    public async Task Release_UnknownKey_DoesNotThrow()
    {
        var store = NewStore();

        await store.ReleaseAsync("missing");
        await store.ReleaseAsync("missing", "token");
    }

    [Fact]
    public async Task UseAfterDispose_ThrowsObjectDisposedException()
    {
        var store = NewStore();
        store.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => store.GetAsync("k"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1)));
    }

    public void Dispose()
    {
        foreach (var store in _stores)
        {
            store.Dispose();
        }
    }
}
