using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DotnetIdempotencyKeys.Tests;

public sealed class CompletionFailureTests
{
    [Fact]
    public async Task CompleteThrows_ResponseIsStillSuccessful_AndKeyIsReleased()
    {
        using var factory = new TestFactory(s =>
        {
            s.RemoveAll<IIdempotencyStore>();
            s.AddSingleton<IIdempotencyStore>(new FailingCompleteStore(new InMemoryIdempotencyStore()));
        });
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/orders", "k1"));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Null(await factory.Store.GetAsync("k1"));

        var second = await client.SendAsync(Http.Post("/orders", "k1"));

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(2, factory.Effects.Get("orders"));
        Assert.Null(await factory.Store.GetAsync("k1"));
    }

    /// <summary>Delegates everything to an inner store except <see cref="CompleteAsync"/>, which always faults.</summary>
    private sealed class FailingCompleteStore(IIdempotencyStore inner) : IIdempotencyStore
    {
        public Task<BeginResult> TryBeginAsync(string key, string fingerprint, DateTimeOffset now, TimeSpan lockTimeout, CancellationToken cancellationToken = default)
            => inner.TryBeginAsync(key, fingerprint, now, lockTimeout, cancellationToken);

        public Task CompleteAsync(string key, CachedResponse response, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
            => Task.FromException(new InvalidOperationException("Store unavailable."));

        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
            => inner.ReleaseAsync(key, cancellationToken);

        public Task<IdempotencyRecord?> GetAsync(string key, CancellationToken cancellationToken = default)
            => inner.GetAsync(key, cancellationToken);

        public Task<int> RemoveExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
            => inner.RemoveExpiredAsync(now, cancellationToken);
    }
}
