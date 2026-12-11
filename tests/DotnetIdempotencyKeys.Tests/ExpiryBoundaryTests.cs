using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DotnetIdempotencyKeys.Tests;

/// <summary>Pins the exact expiry, lock-timeout and cleanup boundaries, shared by every store implementation.</summary>
public abstract class ExpiryBoundaryTestsBase
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan InFlightTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OneMillisecond = TimeSpan.FromMilliseconds(1);

    /// <summary>Builds a factory that uses <paramref name="clock"/> and the store under test.</summary>
    protected abstract TestFactory CreateFactory(ManualClock clock, Action<IdempotencyOptions> configure);

    [Fact]
    public async Task Replay_OneMillisecondBeforeTtl_IsServed()
    {
        var clock = new ManualClock(Start);
        using var factory = Create(clock);
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/orders", "k1"));
        var firstBody = await first.Content.ReadAsStringAsync();
        clock.Advance(Ttl - OneMillisecond);
        var second = await client.SendAsync(Http.Post("/orders", "k1"));

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.True(IsReplay(second));
        Assert.Equal(firstBody, await second.Content.ReadAsStringAsync());
        Assert.Equal(1, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task Retry_ExactlyAtTtl_ExecutesAgain()
    {
        var clock = new ManualClock(Start);
        using var factory = Create(clock);
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/orders", "k1"));
        clock.Advance(Ttl);
        var second = await client.SendAsync(Http.Post("/orders", "k1"));

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.False(IsReplay(second));
        Assert.Equal(2, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task AfterTtl_NewExecutionIsTheOneReplayed()
    {
        var clock = new ManualClock(Start);
        using var factory = Create(clock);
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/orders", "k1"));
        clock.Advance(Ttl);
        var second = await client.SendAsync(Http.Post("/orders", "k1"));
        var third = await client.SendAsync(Http.Post("/orders", "k1"));

        Assert.Equal(1, await IdOf(first));
        Assert.Equal(2, await IdOf(second));
        Assert.True(IsReplay(third));
        Assert.Equal(2, await IdOf(third));
        Assert.Equal(2, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task AfterTtl_DifferentBodyIsAccepted_NotRejectedAs422()
    {
        var clock = new ManualClock(Start);
        using var factory = Create(clock);
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/orders", "k1", "{}"));
        clock.Advance(Ttl);
        var second = await client.SendAsync(Http.Post("/orders", "k1", """{"other":true}"""));

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.False(IsReplay(second));
        Assert.Equal(2, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task Replay_DoesNotExtendTtl()
    {
        var clock = new ManualClock(Start);
        using var factory = Create(clock);
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/orders", "k1"));
        clock.Advance(TimeSpan.FromMinutes(9));
        var replay = await client.SendAsync(Http.Post("/orders", "k1"));
        clock.Advance(TimeSpan.FromMinutes(1));
        var afterTtl = await client.SendAsync(Http.Post("/orders", "k1"));

        Assert.True(IsReplay(replay));
        Assert.Equal(HttpStatusCode.Created, afterTtl.StatusCode);
        Assert.False(IsReplay(afterTtl));
        Assert.Equal(2, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task InFlightLock_OneMillisecondBeforeTimeout_Returns409()
    {
        var clock = new ManualClock(Start);
        using var factory = Create(clock);
        var client = factory.CreateClient();
        await Claim(factory, clock, "k1");

        clock.Advance(InFlightTimeout - OneMillisecond);
        var blocked = await client.SendAsync(Http.Post("/orders", "k1"));

        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal(0, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task InFlightLock_ExactlyAtTimeout_IsTakenOver()
    {
        var clock = new ManualClock(Start);
        using var factory = Create(clock);
        var client = factory.CreateClient();
        await Claim(factory, clock, "k1");

        clock.Advance(InFlightTimeout);
        var taken = await client.SendAsync(Http.Post("/orders", "k1"));

        Assert.Equal(HttpStatusCode.Created, taken.StatusCode);
        Assert.False(IsReplay(taken));
        Assert.Equal(1, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task InFlightLock_DifferentFingerprintBeforeTimeout_Returns422()
    {
        var clock = new ManualClock(Start);
        using var factory = Create(clock);
        var client = factory.CreateClient();
        await Claim(factory, clock, "k1");

        clock.Advance(InFlightTimeout - OneMillisecond);
        var mismatch = await client.SendAsync(Http.Post("/orders", "k1", """{"other":true}"""));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatch.StatusCode);
        Assert.Equal(0, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task Cleanup_AtExactExpiry_RemovesRecord()
    {
        var clock = new ManualClock(Start);
        using var factory = Create(clock);
        await factory.CreateClient().SendAsync(Http.Post("/orders", "k1"));
        var cleanup = CleanupOf(factory);

        clock.Advance(Ttl);
        var removed = await cleanup.RunOnceAsync();

        Assert.Equal(1, removed);
        Assert.Null(await factory.Store.GetAsync("k1"));
    }

    [Fact]
    public async Task Cleanup_OneMillisecondBefore_KeepsRecord()
    {
        var clock = new ManualClock(Start);
        using var factory = Create(clock);
        await factory.CreateClient().SendAsync(Http.Post("/orders", "k1"));
        var cleanup = CleanupOf(factory);

        clock.Advance(Ttl - OneMillisecond);
        var removed = await cleanup.RunOnceAsync();

        Assert.Equal(0, removed);
        Assert.NotNull(await factory.Store.GetAsync("k1"));
    }

    [Fact]
    public async Task Cleanup_RemovesStaleInFlightLocksToo()
    {
        var clock = new ManualClock(Start);
        using var factory = Create(clock);
        await Claim(factory, clock, "k1");
        var cleanup = CleanupOf(factory);

        clock.Advance(TimeSpan.FromSeconds(31));
        var removed = await cleanup.RunOnceAsync();

        Assert.Equal(1, removed);
        Assert.Null(await factory.Store.GetAsync("k1"));
    }

    [Fact]
    public async Task ExpiredButNotCleaned_RecordIsStillVisibleViaGetAsync()
    {
        var clock = new ManualClock(Start);
        using var factory = Create(clock);
        await factory.CreateClient().SendAsync(Http.Post("/orders", "k1"));

        clock.Advance(Ttl);
        var record = await factory.Store.GetAsync("k1");

        Assert.NotNull(record);
        Assert.Equal(IdempotencyStatus.Completed, record.Status);
        Assert.Equal(Start + Ttl, record.ExpiresAt);
    }

    private TestFactory Create(ManualClock clock) =>
        CreateFactory(clock, o =>
        {
            o.Ttl = Ttl;
            o.InFlightTimeout = InFlightTimeout;
        });

    private static async Task Claim(TestFactory factory, ManualClock clock, string key)
    {
        var fingerprint = RequestFingerprint.Compute("POST", "/orders", "{}"u8);
        var claim = await factory.Store.TryBeginAsync(key, fingerprint, clock.GetUtcNow(), InFlightTimeout);
        Assert.Equal(BeginOutcome.Started, claim.Outcome);
    }

    private static IdempotencyCleanupService CleanupOf(TestFactory factory) =>
        factory.Services.GetServices<IHostedService>().OfType<IdempotencyCleanupService>().Single();

    private static bool IsReplay(HttpResponseMessage response) => response.Headers.Contains("Idempotent-Replayed");

    private static async Task<int> IdOf(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("id").GetInt32();
    }
}

/// <summary>Expiry boundaries against the default in-memory store.</summary>
public sealed class InMemoryExpiryBoundaryTests : ExpiryBoundaryTestsBase
{
    protected override TestFactory CreateFactory(ManualClock clock, Action<IdempotencyOptions> configure) =>
        TestFactory.WithClock(clock, configure);
}

/// <summary>Expiry boundaries against the SQLite store, which must agree with the in-memory store.</summary>
public sealed class SqliteExpiryBoundaryTests : ExpiryBoundaryTestsBase
{
    protected override TestFactory CreateFactory(ManualClock clock, Action<IdempotencyOptions> configure) =>
        new(s =>
        {
            s.AddSqliteIdempotencyStore("Data Source=:memory:");
            s.RemoveAll<TimeProvider>();
            s.AddSingleton<TimeProvider>(clock);
            s.Configure<IdempotencyOptions>(configure);
        });
}
