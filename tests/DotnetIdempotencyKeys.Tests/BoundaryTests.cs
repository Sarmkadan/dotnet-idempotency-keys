using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace DotnetIdempotencyKeys.Tests;

/// <summary>Pins the exact off-by-one boundaries of the key length, response cap, capture limit and record expiry.</summary>
public class BoundaryTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task KeyOfExactlyMaxLength_Accepted()
    {
        using var factory = TestFactory.InMemory(o => o.MaxKeyLength = 64);
        var client = factory.CreateClient();
        var key = new string('k', 64);

        var response = await client.SendAsync(Http.Post("/orders", key));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task KeyOneOverMax_Rejected400()
    {
        using var factory = TestFactory.InMemory(o => o.MaxKeyLength = 64);
        var client = factory.CreateClient();
        var key = new string('k', 65);

        var response = await client.SendAsync(Http.Post("/orders", key));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task ResponseExactlyAtCap_IsCachedAndReplayed()
    {
        using var factory = TestFactory.InMemory(o => o.MaxResponseBodyBytes = 100);
        var client = factory.CreateClient();

        var first = await (await client.SendAsync(Http.Post("/sized/100", "k1"))).Content.ReadAsByteArrayAsync();
        var second = await client.SendAsync(Http.Post("/sized/100", "k1"));

        Assert.Equal(100, first.Length);
        Assert.True(second.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(first, await second.Content.ReadAsByteArrayAsync());
        Assert.Equal(1, factory.Effects.Get("sized"));
    }

    [Fact]
    public async Task ResponseOneOverCap_NotCached()
    {
        using var factory = TestFactory.InMemory(o => o.MaxResponseBodyBytes = 100);
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/sized/101", "k1"));
        var second = await client.SendAsync(Http.Post("/sized/101", "k1"));

        Assert.Equal(101, (await first.Content.ReadAsByteArrayAsync()).Length);
        Assert.False(second.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(2, factory.Effects.Get("sized"));
    }

    [Fact]
    public async Task ZeroCap_EmptyResponseIsCached_NonEmptyIsNot()
    {
        using var factory = TestFactory.InMemory(o => o.MaxResponseBodyBytes = 0);
        var client = factory.CreateClient();

        var emptyFirst = await client.SendAsync(Http.Post("/empty-204", "empty"));
        var emptySecond = await client.SendAsync(Http.Post("/empty-204", "empty"));
        var oneByteFirst = await client.SendAsync(Http.Post("/sized/1", "one"));
        var oneByteSecond = await client.SendAsync(Http.Post("/sized/1", "one"));

        Assert.Equal(HttpStatusCode.NoContent, emptyFirst.StatusCode);
        Assert.True(emptySecond.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(1, factory.Effects.Get("empty-204"));

        Assert.Single(await oneByteFirst.Content.ReadAsByteArrayAsync());
        Assert.False(oneByteSecond.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(2, factory.Effects.Get("sized"));
    }

    [Fact]
    public void CaptureStream_TwoWritesSummingToLimit_NotOverflowed()
    {
        var payload = Enumerable.Range(0, 10).Select(i => (byte)i).ToArray();
        using var capture = new CaptureStream(Stream.Null, 10);

        capture.Write(payload, 0, 4);
        capture.Write(payload, 4, 6);

        Assert.False(capture.Overflowed);
        Assert.Equal(payload, capture.Captured);
    }

    [Fact]
    public void CaptureStream_TwoWritesSumOverLimit_Overflowed()
    {
        using var capture = new CaptureStream(Stream.Null, 10);

        capture.Write(new byte[4], 0, 4);
        capture.Write(new byte[7], 0, 7);

        Assert.True(capture.Overflowed);
        Assert.Empty(capture.Captured);
    }

    [Fact]
    public void IsExpired_ExactlyAtExpiresAt_IsTrue()
    {
        var record = NewRecord(Now);

        Assert.True(record.IsExpired(Now));
    }

    [Fact]
    public void IsExpired_OneMillisecondBeforeExpiresAt_IsFalse()
    {
        var record = NewRecord(Now);

        Assert.False(record.IsExpired(Now.AddMilliseconds(-1)));
    }

    private static IdempotencyRecord NewRecord(DateTimeOffset expiresAt) =>
        new("k1", "fp", IdempotencyStatus.Completed, Now.AddMinutes(-1), expiresAt, null);
}
