using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace DotnetIdempotencyKeys.Tests;

/// <summary>Pins the <c>HeaderName</c>, <c>ReplayedHeaderName</c> and <c>Methods</c> options.</summary>
public sealed class HeaderAndMethodOptionsTests
{
    [Fact]
    public async Task CustomHeaderName_IsUsedForKey()
    {
        using var factory = TestFactory.InMemory(o => o.HeaderName = "X-Idempotency-Key");
        var client = factory.CreateClient();

        var first = await client.SendAsync(PostWith("/orders", "X-Idempotency-Key", "k1"));
        var second = await client.SendAsync(PostWith("/orders", "X-Idempotency-Key", "k1"));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task CustomHeaderName_DefaultHeaderIsIgnored()
    {
        using var factory = TestFactory.InMemory(o => o.HeaderName = "X-Idempotency-Key");
        var client = factory.CreateClient();

        await client.SendAsync(PostWith("/orders", "Idempotency-Key", "k1"));
        await client.SendAsync(PostWith("/orders", "Idempotency-Key", "k1"));

        Assert.Equal(2, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task CustomHeaderName_AppearsInMissingKeyProblemDetail()
    {
        using var factory = TestFactory.InMemory(o => o.HeaderName = "X-Idempotency-Key");
        var client = factory.CreateClient();

        var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/strict")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("X-Idempotency-Key", await response.Content.ReadAsStringAsync());
        Assert.Equal(0, factory.Effects.Get("strict"));
    }

    [Fact]
    public async Task HeaderName_LookupIsCaseInsensitive()
    {
        using var factory = TestFactory.InMemory();
        var client = factory.CreateClient();

        var first = new HttpRequestMessage(HttpMethod.Post, "/orders")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        first.Headers.TryAddWithoutValidation("idempotency-key", "k1");
        var second = new HttpRequestMessage(HttpMethod.Post, "/orders")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        second.Headers.TryAddWithoutValidation("idempotency-key", "k1");

        await client.SendAsync(first);
        var replay = await client.SendAsync(second);

        Assert.Equal("true", replay.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task CustomReplayedHeaderName_IsEmitted()
    {
        using var factory = TestFactory.InMemory(o => o.ReplayedHeaderName = "X-Replayed");
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/orders", "k1"));
        var second = await client.SendAsync(Http.Post("/orders", "k1"));

        Assert.False(first.Headers.Contains("X-Replayed"));
        Assert.False(first.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal("true", second.Headers.GetValues("X-Replayed").Single());
        Assert.False(second.Headers.Contains("Idempotent-Replayed"));
    }

    [Fact]
    public async Task Methods_AddPut_MakesPutIdempotent()
    {
        using var factory = TestFactory.InMemory(o => o.Methods.Add("PUT"));
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/put", "k1", method: "PUT"));
        await client.SendAsync(Http.Post("/put", "k1", method: "PUT"));

        Assert.Equal(1, factory.Effects.Get("put"));
    }

    [Fact]
    public async Task Methods_AddLowercase_Works()
    {
        using var factory = TestFactory.InMemory(o => o.Methods.Add("put"));
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/put", "k1", method: "PUT"));
        var second = await client.SendAsync(Http.Post("/put", "k1", method: "PUT"));

        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, factory.Effects.Get("put"));
    }

    [Fact]
    public async Task Methods_RemovePost_DisablesPost()
    {
        using var factory = TestFactory.InMemory(o => o.Methods.Remove("POST"));
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/orders", "k1"));
        await client.SendAsync(Http.Post("/orders", "k1"));
        var missingKey = await client.SendAsync(Http.Post("/strict", null));

        Assert.Equal(2, factory.Effects.Get("orders"));
        Assert.Equal(HttpStatusCode.OK, missingKey.StatusCode);
    }

    [Fact]
    public async Task Patch_IsIdempotentByDefault()
    {
        var calls = 0;
        await using var app = await StartMethodHostAsync(() => calls++, "PATCH");
        var client = app.GetTestClient();

        await client.SendAsync(Http.Post("/m", "k1", method: "PATCH"));
        await client.SendAsync(Http.Post("/m", "k1", method: "PATCH"));

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Delete_IsNotIdempotentByDefault()
    {
        var calls = 0;
        await using var app = await StartMethodHostAsync(() => calls++, "DELETE");
        var client = app.GetTestClient();

        await client.SendAsync(Http.Post("/m", "k1", method: "DELETE"));
        await client.SendAsync(Http.Post("/m", "k1", method: "DELETE"));

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task SameKey_PostThenPatch_SamePath_Returns422()
    {
        var calls = 0;
        await using var app = await StartMethodHostAsync(() => calls++, "POST", "PATCH");
        var client = app.GetTestClient();

        var post = await client.SendAsync(Http.Post("/m", "k1"));
        var patch = await client.SendAsync(Http.Post("/m", "k1", method: "PATCH"));

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, patch.StatusCode);
        Assert.Equal(1, calls);
    }

    private static HttpRequestMessage PostWith(string path, string headerName, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(headerName, key);
        return request;
    }

    private static async Task<WebApplication> StartMethodHostAsync(Action onCall, params string[] methods)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddIdempotency();
        var app = builder.Build();
        app.UseIdempotency();
        app.MapMethods("/m", methods, () =>
        {
            onCall();
            return Results.Ok();
        }).RequireIdempotency();
        await app.StartAsync();
        return app;
    }
}
