namespace DotnetIdempotencyKeys.Tests;

public abstract class StoreTestsBase
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    protected abstract IIdempotencyStore CreateStore();

    private static CachedResponse Response(int status = 201) => new(
        status,
        new Dictionary<string, string[]> { ["Content-Type"] = ["application/json"], ["Location"] = ["/x/1"] },
        [0, 1, 2, 255]);

    [Fact]
    public async Task TryBegin_NewKey_Starts()
    {
        var store = CreateStore();

        var result = await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.Started, result.Outcome);
        var record = await store.GetAsync("k");
        Assert.Equal(IdempotencyStatus.InProgress, record!.Status);
        Assert.Equal(Now.AddMinutes(1), record.ExpiresAt);
    }

    [Fact]
    public async Task TryBegin_Twice_ReportsInProgress()
    {
        var store = CreateStore();
        await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));

        var result = await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.InProgress, result.Outcome);
    }

    [Fact]
    public async Task TryBegin_DifferentFingerprint_ReportsMismatch()
    {
        var store = CreateStore();
        await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));

        var result = await store.TryBeginAsync("k", "other", Now, TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.FingerprintMismatch, result.Outcome);
    }

    [Fact]
    public async Task Complete_ThenBegin_ReturnsCachedResponseRoundTrip()
    {
        var store = CreateStore();
        await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));
        await store.CompleteAsync("k", Response(), Now.AddHours(1));

        var result = await store.TryBeginAsync("k", "fp", Now.AddMinutes(30), TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.Completed, result.Outcome);
        var cached = result.Existing!.Response!;
        Assert.Equal(201, cached.StatusCode);
        Assert.Equal(new byte[] { 0, 1, 2, 255 }, cached.Body);
        Assert.Equal(["/x/1"], cached.Headers["Location"]);
    }

    [Fact]
    public async Task CompletedResponse_Headers_AreCaseInsensitive()
    {
        var store = CreateStore();
        await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));
        await store.CompleteAsync("k", Response(), Now.AddHours(1));

        var result = await store.TryBeginAsync("k", "fp", Now.AddMinutes(30), TimeSpan.FromMinutes(1));

        var cached = result.Existing!.Response!;
        Assert.Equal(["/x/1"], cached.Headers["location"]);
        Assert.True(cached.Headers.ContainsKey("CONTENT-TYPE"));
        Assert.Equal(2, cached.Headers.Count);
    }

    [Fact]
    public async Task GetAsync_CompletedResponse_Headers_AreCaseInsensitive()
    {
        var store = CreateStore();
        await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));
        await store.CompleteAsync("k", Response(), Now.AddHours(1));

        var cached = (await store.GetAsync("k"))!.Response!;

        Assert.Equal(["/x/1"], cached.Headers["location"]);
        Assert.True(cached.Headers.ContainsKey("CONTENT-TYPE"));
        Assert.Equal(2, cached.Headers.Count);
    }

    [Fact]
    public async Task Complete_DetachesFromCallerDictionary()
    {
        var store = CreateStore();
        var headers = new Dictionary<string, string[]> { ["Content-Type"] = ["application/json"], ["Location"] = ["/x/1"] };
        await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));
        await store.CompleteAsync("k", new CachedResponse(201, headers, [1]), Now.AddHours(1));

        headers["X-Late"] = ["mutated"];

        var cached = (await store.GetAsync("k"))!.Response!;
        Assert.Equal(2, cached.Headers.Count);
    }

    [Fact]
    public async Task Release_InProgress_FreesKey()
    {
        var store = CreateStore();
        await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));

        await store.ReleaseAsync("k");

        Assert.Null(await store.GetAsync("k"));
        Assert.Equal(BeginOutcome.Started, (await store.TryBeginAsync("k", "fp2", Now, TimeSpan.FromMinutes(1))).Outcome);
    }

    [Fact]
    public async Task Release_Completed_KeepsRecord()
    {
        var store = CreateStore();
        await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));
        await store.CompleteAsync("k", Response(), Now.AddHours(1));

        await store.ReleaseAsync("k");

        Assert.Equal(IdempotencyStatus.Completed, (await store.GetAsync("k"))!.Status);
    }

    [Fact]
    public async Task Complete_UnknownKey_IsIgnored()
    {
        var store = CreateStore();

        await store.CompleteAsync("missing", Response(), Now.AddHours(1));

        Assert.Null(await store.GetAsync("missing"));
    }

    [Fact]
    public async Task TryBegin_ExpiredRecord_IsReclaimedEvenWithNewFingerprint()
    {
        var store = CreateStore();
        await store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1));
        await store.CompleteAsync("k", Response(), Now.AddMinutes(5));

        var result = await store.TryBeginAsync("k", "new", Now.AddMinutes(5), TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.Started, result.Outcome);
        var record = await store.GetAsync("k");
        Assert.Equal("new", record!.Fingerprint);
        Assert.Null(record.Response);
    }

    [Fact]
    public async Task RemoveExpired_RemovesOnlyExpired()
    {
        var store = CreateStore();
        await store.TryBeginAsync("old", "fp", Now, TimeSpan.FromMinutes(1));
        await store.TryBeginAsync("fresh", "fp", Now, TimeSpan.FromMinutes(10));

        var removed = await store.RemoveExpiredAsync(Now.AddMinutes(2));

        Assert.Equal(1, removed);
        Assert.Null(await store.GetAsync("old"));
        Assert.NotNull(await store.GetAsync("fresh"));
    }

    [Fact]
    public async Task TryBegin_ParallelSameKey_ExactlyOneStarts()
    {
        var store = CreateStore();

        var results = await Task.WhenAll(Enumerable.Range(0, 50)
            .Select(_ => Task.Run(() => store.TryBeginAsync("k", "fp", Now, TimeSpan.FromMinutes(1)))));

        Assert.Equal(1, results.Count(r => r.Outcome == BeginOutcome.Started));
        Assert.Equal(49, results.Count(r => r.Outcome == BeginOutcome.InProgress));
    }
}

public sealed class InMemoryStoreTests : StoreTestsBase
{
    protected override IIdempotencyStore CreateStore() => new InMemoryIdempotencyStore();
}

public sealed class SqliteStoreTests : StoreTestsBase, IDisposable
{
    private readonly List<SqliteIdempotencyStore> _stores = [];

    protected override IIdempotencyStore CreateStore()
    {
        var store = new SqliteIdempotencyStore("Data Source=:memory:");
        _stores.Add(store);
        return store;
    }

    [Fact]
    public void Constructor_RejectsUnsafeTableName()
    {
        Assert.Throws<ArgumentException>(() => new SqliteIdempotencyStore("Data Source=:memory:", "x; DROP TABLE y"));
    }

    [Fact]
    public async Task FileDatabase_PersistsAcrossStoreInstances()
    {
        var path = Path.Combine(Path.GetTempPath(), $"idem-{Guid.NewGuid():N}.db");
        try
        {
            var cs = $"Data Source={path};Pooling=False";
            using (var first = new SqliteIdempotencyStore(cs))
            {
                await first.TryBeginAsync("k", "fp", DateTimeOffset.UnixEpoch, TimeSpan.FromDays(1));
            }

            using var second = new SqliteIdempotencyStore(cs);
            var result = await second.TryBeginAsync("k", "fp", DateTimeOffset.UnixEpoch, TimeSpan.FromDays(1));

            Assert.Equal(BeginOutcome.InProgress, result.Outcome);
        }
        finally
        {
            File.Delete(path);
        }
    }

    public void Dispose()
    {
        foreach (var store in _stores)
        {
            store.Dispose();
        }
    }
}
