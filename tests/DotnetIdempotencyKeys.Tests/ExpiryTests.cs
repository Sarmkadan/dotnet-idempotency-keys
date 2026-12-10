using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DotnetIdempotencyKeys.Tests;

public class ExpiryTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CompletedKey_AfterTtl_ExecutesAgain()
    {
        var clock = new ManualClock(Start);
        using var factory = TestFactory.WithClock(clock, o => o.Ttl = TimeSpan.FromMinutes(10));
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/orders", "k1"));
        clock.Advance(TimeSpan.FromMinutes(11));
        var again = await client.SendAsync(Http.Post("/orders", "k1", """{"other":true}"""));

        Assert.Equal(HttpStatusCode.Created, again.StatusCode);
        Assert.Equal(2, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task StaleInFlightLock_IsTakenOverAfterTimeout()
    {
        var clock = new ManualClock(Start);
        using var factory = TestFactory.WithClock(clock, o => o.InFlightTimeout = TimeSpan.FromSeconds(30));
        var client = factory.CreateClient();
        var fp = RequestFingerprint.Compute("POST", "/orders", "{}"u8);
        await factory.Store.TryBeginAsync("k1", fp, clock.GetUtcNow(), TimeSpan.FromSeconds(30));

        var blocked = await client.SendAsync(Http.Post("/orders", "k1"));
        clock.Advance(TimeSpan.FromSeconds(31));
        var taken = await client.SendAsync(Http.Post("/orders", "k1"));

        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal(HttpStatusCode.Created, taken.StatusCode);
    }

    [Fact]
    public async Task CleanupService_RemovesExpiredRecords()
    {
        var clock = new ManualClock(Start);
        using var factory = TestFactory.WithClock(clock, o => o.Ttl = TimeSpan.FromMinutes(1));
        var client = factory.CreateClient();
        await client.SendAsync(Http.Post("/orders", "k1"));
        await client.SendAsync(Http.Post("/orders", "k2"));
        var cleanup = factory.Services.GetServices<IHostedService>().OfType<IdempotencyCleanupService>().Single();

        var before = await cleanup.RunOnceAsync();
        clock.Advance(TimeSpan.FromMinutes(2));
        var after = await cleanup.RunOnceAsync();

        Assert.Equal(0, before);
        Assert.Equal(2, after);
        Assert.Null(await factory.Store.GetAsync("k1"));
    }
}
