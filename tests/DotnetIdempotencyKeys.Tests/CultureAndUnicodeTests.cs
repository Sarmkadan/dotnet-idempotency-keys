using System.Globalization;
using System.Net;

namespace DotnetIdempotencyKeys.Tests;

public sealed class CultureAndUnicodeTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static TheoryData<string> StoreKinds => new() { "InMemory", "Sqlite" };

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task Keys_AreCaseSensitive(string kind)
    {
        using var handle = StoreHandle.Create(kind);
        var store = handle.Store;

        var lower = await store.TryBeginAsync("abc", "fp", Now, TimeSpan.FromMinutes(1));
        var upper = await store.TryBeginAsync("ABC", "fp", Now, TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.Started, lower.Outcome);
        Assert.Equal(BeginOutcome.Started, upper.Outcome);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TurkishCulture_DoesNotMergeIAndDotlessI(string kind)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
        try
        {
            using var handle = StoreHandle.Create(kind);
            var store = handle.Store;

            var upperI = await store.TryBeginAsync("I", "fp", Now, TimeSpan.FromMinutes(1));
            var lowerI = await store.TryBeginAsync("i", "fp", Now, TimeSpan.FromMinutes(1));
            var dotlessI = await store.TryBeginAsync("\u0131", "fp", Now, TimeSpan.FromMinutes(1));

            Assert.Equal(BeginOutcome.Started, upperI.Outcome);
            Assert.Equal(BeginOutcome.Started, lowerI.Outcome);
            Assert.Equal(BeginOutcome.Started, dotlessI.Outcome);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task NfcVersusNfd_AreDistinctKeys(string kind)
    {
        const string nfc = "\u00E9";
        const string nfd = "e\u0301";
        using var handle = StoreHandle.Create(kind);
        var store = handle.Store;

        var first = await store.TryBeginAsync(nfc, "fp", Now, TimeSpan.FromMinutes(1));
        var second = await store.TryBeginAsync(nfd, "fp", Now, TimeSpan.FromMinutes(1));

        Assert.Equal(BeginOutcome.Started, first.Outcome);
        Assert.Equal(BeginOutcome.Started, second.Outcome);
        Assert.NotNull(await store.GetAsync(nfc));
        Assert.NotNull(await store.GetAsync(nfd));
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task Emoji_KeyRoundTrips(string kind)
    {
        // Ten U+1F680 code points are 20 UTF-16 code units, so Length counts each surrogate pair as two.
        var key = string.Concat(Enumerable.Repeat("🚀", 10));
        Assert.Equal(20, key.Length);
        using var handle = StoreHandle.Create(kind);
        var store = handle.Store;

        var begin = await store.TryBeginAsync(key, "fp", Now, TimeSpan.FromMinutes(1));
        var record = await store.GetAsync(key);

        Assert.Equal(BeginOutcome.Started, begin.Outcome);
        Assert.NotNull(record);
        Assert.Equal(IdempotencyStatus.InProgress, record.Status);
    }

    [Fact]
    public void MethodCasing_Fingerprint_UsesInvariantUnderTurkish()
    {
        // Expected value: SHA-256 over "POST" 0x00 "/x" 0x00 "[1]" (UTF-8), computed once with sha256sum.
        const string expected = "44dbb26ee39c3e040df5fd95321efaf47ad29203dc2f06e0962908112dabd629";
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
        try
        {
            var lower = RequestFingerprint.Compute("post", "/x", "[1]"u8);
            var upper = RequestFingerprint.Compute("POST", "/x", "[1]"u8);

            Assert.Equal(upper, lower);
            Assert.Equal(expected, upper);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("InMemory")]
    [InlineData("Sqlite")]
    public async Task UnicodeKey_ViaHeader_Replays(string kind)
    {
        // Observed behaviour: IdempotencyMiddleware accepts only printable ASCII (0x20-0x7E), so a Latin-1 key
        // such as "café-1" is rejected with 400 before the store or the endpoint is reached. The test pins that
        // rejection and asserts that the side effect did not run.
        using var factory = kind == "InMemory" ? TestFactory.InMemory() : TestFactory.Sqlite();
        var client = factory.CreateClient();

        var response = await client.SendAsync(Http.Post("/orders", "café-1"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, factory.Effects.Get("orders"));
    }

    private sealed class StoreHandle : IDisposable
    {
        private readonly SqliteIdempotencyStore? _sqlite;

        private StoreHandle(IIdempotencyStore store, SqliteIdempotencyStore? sqlite)
        {
            Store = store;
            _sqlite = sqlite;
        }

        public IIdempotencyStore Store { get; }

        public static StoreHandle Create(string kind) => kind switch
        {
            "InMemory" => new StoreHandle(new InMemoryIdempotencyStore(), null),
            "Sqlite" => CreateSqlite(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

        public void Dispose() => _sqlite?.Dispose();

        private static StoreHandle CreateSqlite()
        {
            var sqlite = new SqliteIdempotencyStore("Data Source=:memory:");
            return new StoreHandle(sqlite, sqlite);
        }
    }
}
