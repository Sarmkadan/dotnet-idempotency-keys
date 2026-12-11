using System.IO.Compression;
using System.Net;
using System.Text;

namespace DotnetIdempotencyKeys.Tests;

public abstract class MiddlewareTestsBase
{
    protected abstract TestFactory CreateFactory(Action<IdempotencyOptions>? options = null);

    private static readonly string[] MultiValues = ["first", "second"];

    [Fact]
    public async Task Retry_WithSameKeyAndBody_ReplaysWithoutSecondSideEffect()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/orders", "k1", """{"a":1}"""));
        var second = await client.SendAsync(Http.Post("/orders", "k1", """{"a":1}"""));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(await first.Content.ReadAsByteArrayAsync(), await second.Content.ReadAsByteArrayAsync());
        Assert.Equal(first.Headers.Location, second.Headers.Location);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.False(first.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(1, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task Replay_PreservesContentEncodingOfCompressedBody()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/gzip", "k1"));
        var second = await client.SendAsync(Http.Post("/gzip", "k1"));

        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal("gzip", Assert.Single(second.Content.Headers.ContentEncoding));
        Assert.Contains("Accept-Encoding", second.Headers.Vary);

        var firstBytes = await first.Content.ReadAsByteArrayAsync();
        var secondBytes = await second.Content.ReadAsByteArrayAsync();
        Assert.Equal(firstBytes, secondBytes);

        using var input = new MemoryStream(secondBytes);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        Assert.Equal("{\"n\":1}", Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal(1, factory.Effects.Get("gzip"));
    }

    [Fact]
    public async Task Replay_DropsHeadersOutsideAllowlist()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/orders", "k1"));
        var second = await client.SendAsync(Http.Post("/orders", "k1"));

        Assert.True(first.Headers.Contains("X-Not-Allowlisted"));
        Assert.False(second.Headers.Contains("X-Not-Allowlisted"));
        Assert.Equal(first.Content.Headers.ContentType, second.Content.Headers.ContentType);
    }

    [Fact]
    public async Task Replay_IncludesCustomAllowlistedHeader()
    {
        using var factory = CreateFactory(o => o.ReplayHeaders.Add("X-Not-Allowlisted"));
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/orders", "k1"));
        var second = await client.SendAsync(Http.Post("/orders", "k1"));

        Assert.Equal(first.Headers.GetValues("X-Not-Allowlisted"), second.Headers.GetValues("X-Not-Allowlisted"));
    }

    [Fact]
    public async Task SameKey_DifferentBody_Returns422()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/orders", "k1", """{"a":1}"""));
        var second = await client.SendAsync(Http.Post("/orders", "k1", """{"a":2}"""));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, second.StatusCode);
        Assert.Equal("application/problem+json", second.Content.Headers.ContentType?.MediaType);
        Assert.Equal(1, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task SameKey_DifferentPath_Returns422()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/orders", "k1"));
        var second = await client.SendAsync(Http.Post("/attribute", "k1"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, second.StatusCode);
        Assert.Equal(0, factory.Effects.Get("attribute"));
    }

    [Fact]
    public async Task DifferentKeys_ExecuteIndependently()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/orders", "k1"));
        await client.SendAsync(Http.Post("/orders", "k2"));

        Assert.Equal(2, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task MissingKey_OnOptionalEndpoint_PassesThrough()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/orders", null));
        await client.SendAsync(Http.Post("/orders", null));

        Assert.Equal(2, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task MissingKey_OnRequiredEndpoint_Returns400()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var response = await client.SendAsync(Http.Post("/strict", null));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, factory.Effects.Get("strict"));
    }

    [Fact]
    public async Task MissingKey_WithGlobalRequireKey_Returns400()
    {
        using var factory = CreateFactory(o => o.RequireKey = true);
        var client = factory.CreateClient();

        var response = await client.SendAsync(Http.Post("/orders", null));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task TooLongKey_Returns400()
    {
        using var factory = CreateFactory(o => o.MaxKeyLength = 8);
        var client = factory.CreateClient();

        var response = await client.SendAsync(Http.Post("/orders", "123456789"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task MultipleKeyValues_Returns400()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var request = Http.Post("/orders", "a");
        request.Headers.Add("Idempotency-Key", "b");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task EndpointWithoutMetadata_IsNotIdempotent()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/plain", "k1"));
        await client.SendAsync(Http.Post("/plain", "k1"));

        Assert.Equal(2, factory.Effects.Get("plain"));
    }

    [Fact]
    public async Task MethodNotInList_IsNotIdempotent()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/put", "k1", method: "PUT"));
        await client.SendAsync(Http.Post("/put", "k1", method: "PUT"));

        Assert.Equal(2, factory.Effects.Get("put"));
    }

    [Fact]
    public async Task IdempotentAttribute_OnMinimalApiHandler_Works()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/attribute", "k1"));
        var second = await client.SendAsync(Http.Post("/attribute", "k1"));

        Assert.Equal(1, factory.Effects.Get("attribute"));
        Assert.True(second.Headers.Contains("Idempotent-Replayed"));
    }

    [Fact]
    public async Task IdempotentAttribute_OnController_ReplaysAndRequiresKey()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var missing = await client.SendAsync(Http.Post("/payments", null, """{"amount":5}"""));
        var first = await client.SendAsync(Http.Post("/payments", "p1", """{"amount":5}"""));
        var second = await client.SendAsync(Http.Post("/payments", "p1", """{"amount":5}"""));

        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal(1, factory.Effects.Get("payments"));
    }

    [Fact]
    public async Task HandlerThrows_KeyIsReleasedForRetry()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/throws", "k1"));
        var second = await client.SendAsync(Http.Post("/throws", "k1"));

        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, second.StatusCode);
        Assert.Equal(2, factory.Effects.Get("throws"));
        Assert.Null(await factory.Store.GetAsync("k1"));
    }

    [Fact]
    public async Task HandlerCancels_KeyIsReleasedAndRetryExecutes()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/canceled", "k1"));
        Assert.Null(await factory.Store.GetAsync("k1"));

        await client.SendAsync(Http.Post("/canceled", "k1"));

        Assert.Equal(2, factory.Effects.Get("canceled"));
        Assert.Null(await factory.Store.GetAsync("k1"));
    }

    [Fact]
    public async Task ServerError_IsNotCachedByDefault()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/server-error", "k1"));
        await client.SendAsync(Http.Post("/server-error", "k1"));

        Assert.Equal(2, factory.Effects.Get("server-error"));
    }

    [Fact]
    public async Task ServerError_IsCachedWhenEnabled()
    {
        using var factory = CreateFactory(o => o.CacheServerErrors = true);
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/server-error", "k1"));
        var second = await client.SendAsync(Http.Post("/server-error", "k1"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.Equal(1, factory.Effects.Get("server-error"));
    }

    [Fact]
    public async Task TransientStatus_IsNotCached_AndRetryExecutes()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/throttled", "k1"));
        var second = await client.SendAsync(Http.Post("/throttled", "k1"));
        var third = await client.SendAsync(Http.Post("/throttled", "k1"));

        Assert.Equal(HttpStatusCode.TooManyRequests, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.False(second.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(HttpStatusCode.OK, third.StatusCode);
        Assert.Equal("true", third.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(2, factory.Effects.Get("throttled"));
    }

    [Fact]
    public async Task TransientStatus_IsCachedWhenSetIsCleared()
    {
        using var factory = CreateFactory(o => o.NonCacheableStatusCodes.Clear());
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/throttled", "k1"));
        var second = await client.SendAsync(Http.Post("/throttled", "k1"));

        Assert.Equal(HttpStatusCode.TooManyRequests, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, factory.Effects.Get("throttled"));
    }

    [Fact]
    public async Task TransientStatus_ReleasesKey()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/throttled", "k1"));

        Assert.Null(await factory.Store.GetAsync("k1"));
    }

    [Fact]
    public async Task ResponseOverSizeCap_IsPassedThroughButNotCached()
    {
        using var factory = CreateFactory(o => o.MaxResponseBodyBytes = 1024);
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/big", "k1"));
        var second = await client.SendAsync(Http.Post("/big", "k1"));

        Assert.Equal(4096, (await first.Content.ReadAsStringAsync()).Length);
        Assert.False(second.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(2, factory.Effects.Get("big"));
    }

    [Fact]
    public async Task BinaryBody_ReplaysByteForByte()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var first = await (await client.SendAsync(Http.Post("/binary", "k1"))).Content.ReadAsByteArrayAsync();
        var second = await (await client.SendAsync(Http.Post("/binary", "k1"))).Content.ReadAsByteArrayAsync();

        Assert.Equal(256, first.Length);
        Assert.Equal(first, second);
        Assert.Equal(1, factory.Effects.Get("binary"));
    }

    [Fact]
    public async Task EmptyBody204_ReplaysAsNoContent()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/empty-204", "k1"));
        var second = await client.SendAsync(Http.Post("/empty-204", "k1"));

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        Assert.Empty(await second.Content.ReadAsByteArrayAsync());
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, factory.Effects.Get("empty-204"));
    }

    [Fact]
    public async Task MultiValueAllowlistedHeader_ReplaysAllValuesInOrder()
    {
        using var factory = CreateFactory(o => o.ReplayHeaders.Add("X-Multi-Value"));
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/multi-value", "k1"));
        var second = await client.SendAsync(Http.Post("/multi-value", "k1"));

        Assert.Equal(MultiValues, first.Headers.GetValues("X-Multi-Value"));
        Assert.Equal(MultiValues, second.Headers.GetValues("X-Multi-Value"));
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, factory.Effects.Get("multi-value"));
    }

    [Fact]
    public async Task ResponseAtExactBodyCap_IsCachedAndReplayed()
    {
        using var factory = CreateFactory(o => o.MaxResponseBodyBytes = 1024);
        var client = factory.CreateClient();

        var first = await (await client.SendAsync(Http.Post("/sized/1024", "k1"))).Content.ReadAsByteArrayAsync();
        var second = await client.SendAsync(Http.Post("/sized/1024", "k1"));

        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(first, await second.Content.ReadAsByteArrayAsync());
        Assert.Equal(1024, first.Length);
        Assert.Equal(1, factory.Effects.Get("sized"));
    }

    [Fact]
    public async Task ResponseOneByteOverBodyCap_IsNotCached()
    {
        using var factory = CreateFactory(o => o.MaxResponseBodyBytes = 1024);
        var client = factory.CreateClient();

        var first = await (await client.SendAsync(Http.Post("/sized/1025", "k1"))).Content.ReadAsByteArrayAsync();
        var second = await client.SendAsync(Http.Post("/sized/1025", "k1"));

        Assert.False(second.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(1025, first.Length);
        Assert.Equal(1025, (await second.Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal(2, factory.Effects.Get("sized"));
    }

    [Fact]
    public async Task BodyWriterResponse_IsCapturedAndReplayed()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/body-writer", "k1"));
        var second = await client.SendAsync(Http.Post("/body-writer", "k1"));

        Assert.Equal("part-1-1;part-2", await first.Content.ReadAsStringAsync());
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal("part-1-1;part-2", await second.Content.ReadAsStringAsync());
        Assert.Equal(1, factory.Effects.Get("body-writer"));
    }

    [Fact]
    public async Task StartAsyncWithMidBodyFlush_IsCapturedAndReplayed()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/start-flush", "k1"));
        var second = await client.SendAsync(Http.Post("/start-flush", "k1"));

        Assert.Equal("head-1;tail", await first.Content.ReadAsStringAsync());
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal("head-1;tail", await second.Content.ReadAsStringAsync());
        Assert.Equal(1, factory.Effects.Get("start-flush"));
    }

    [Fact]
    public async Task ConcurrentDuplicate_WhileInFlight_Returns409()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var effects = factory.Effects;

        var firstTask = client.SendAsync(Http.Post("/slow", "k1"));
        await WaitUntilAsync(() => effects.Get("slow-started") == 1);

        var duplicate = await client.SendAsync(Http.Post("/slow", "k1"));
        effects.Gate.SetResult();
        var first = await firstTask;
        var replay = await client.SendAsync(Http.Post("/slow", "k1"));

        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.True(duplicate.Headers.Contains("Retry-After"));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        Assert.Equal(1, effects.Get("slow"));
    }

    [Fact]
    public async Task ParallelRace_ExactlyOneExecutes()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var effects = factory.Effects;

        var tasks = Enumerable.Range(0, 20).Select(_ => client.SendAsync(Http.Post("/slow", "race"))).ToList();
        await WaitUntilAsync(() => effects.Get("slow-started") == 1);
        await WaitUntilAsync(() => tasks.Count(t => t.IsCompleted) == 19);
        effects.Gate.SetResult();
        var responses = await Task.WhenAll(tasks);

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(19, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(1, effects.Get("slow-started"));
    }

    [Fact]
    public async Task ParallelRace_DistinctKeys_AllExecute()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 25)
            .Select(i => client.SendAsync(Http.Post("/orders", $"key-{i}"))));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        Assert.Equal(25, factory.Effects.Get("orders"));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not met in time.");
            }

            await Task.Delay(10);
        }
    }
}

public sealed class InMemoryMiddlewareTests : MiddlewareTestsBase
{
    protected override TestFactory CreateFactory(Action<IdempotencyOptions>? options = null) => TestFactory.InMemory(options);
}

public sealed class SqliteMiddlewareTests : MiddlewareTestsBase
{
    protected override TestFactory CreateFactory(Action<IdempotencyOptions>? options = null) => TestFactory.Sqlite(options);
}
