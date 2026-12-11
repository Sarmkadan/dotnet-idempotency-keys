using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace DotnetIdempotencyKeys.Tests;

/// <summary>Pins how route-group, class and inherited <see cref="IIdempotencyMetadata"/> combine with endpoint and action metadata.</summary>
public sealed class EndpointMetadataTests
{
    [Fact]
    public async Task Group_AppliesToChildEndpoint()
    {
        var run = NewRun();
        await using var app = await StartAppAsync(run);
        var client = app.GetTestClient();

        var first = await client.SendAsync(Http.Post("/g/a", "k1"));
        var second = await client.SendAsync(Http.Post("/g/a", "k1"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, EndpointRunCounter.Get(run, "g-a"));
    }

    [Fact]
    public async Task Group_RequireKeyTrue_RejectsMissingKey()
    {
        var run = NewRun();
        await using var app = await StartAppAsync(run);
        var client = app.GetTestClient();

        var response = await client.SendAsync(Http.Post("/g/a", null));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, EndpointRunCounter.Get(run, "g-a"));
    }

    [Fact]
    public async Task Endpoint_NullRequireKey_OverridesGroup_AndFallsBackToGlobalOption()
    {
        // The endpoint's RequireIdempotency() carries a null RequireKey, which is the last metadata of its type,
        // so the group's true is not consulted and the global option decides.
        var run = NewRun();
        await using (var defaults = await StartAppAsync(run))
        {
            var response = await defaults.GetTestClient().SendAsync(Http.Post("/g/b", null));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, EndpointRunCounter.Get(run, "g-b"));
        }

        var strictRun = NewRun();
        await using var strict = await StartAppAsync(strictRun, o => o.RequireKey = true);
        var rejected = await strict.GetTestClient().SendAsync(Http.Post("/g/b", null));

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(0, EndpointRunCounter.Get(strictRun, "g-b"));
    }

    [Fact]
    public async Task Endpoint_RequireKeyFalse_OverridesGroupAndGlobal()
    {
        var run = NewRun();
        await using var app = await StartAppAsync(run, o => o.RequireKey = true);
        var client = app.GetTestClient();

        var response = await client.SendAsync(Http.Post("/g/c", null));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, EndpointRunCounter.Get(run, "g-c"));
    }

    [Fact]
    public async Task Group_GetMethod_IsNotHandled()
    {
        var run = NewRun();
        await using var app = await StartAppAsync(run);
        var client = app.GetTestClient();

        var first = await client.SendAsync(Http.Post("/g/a", "k1", method: "GET"));
        var second = await client.SendAsync(Http.Post("/g/a", "k1", method: "GET"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.False(second.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(2, EndpointRunCounter.Get(run, "g-get-a"));
    }

    [Fact]
    public async Task ControllerClassAttribute_AppliesToActions()
    {
        var run = NewRun();
        await using var app = await StartAppAsync(run);
        var client = app.GetTestClient();

        var missing = await client.SendAsync(Http.Post("/meta/inherit", null));
        var first = await client.SendAsync(Http.Post("/meta/inherit", "k1"));
        var second = await client.SendAsync(Http.Post("/meta/inherit", "k1"));

        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, EndpointRunCounter.Get(run, "meta-inherit"));
    }

    [Fact]
    public async Task ActionAttribute_WithoutRequireKey_OverridesClass()
    {
        // The action's [Idempotent] has a null RequireKey, so the class-level true does not apply to it.
        var run = NewRun();
        await using var app = await StartAppAsync(run);
        var client = app.GetTestClient();

        var response = await client.SendAsync(Http.Post("/meta/plain", null));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, EndpointRunCounter.Get(run, "meta-plain"));
    }

    [Fact]
    public async Task ActionAttribute_RequireKeyFalse_OverridesClass()
    {
        var run = NewRun();
        await using var app = await StartAppAsync(run);
        var client = app.GetTestClient();

        var response = await client.SendAsync(Http.Post("/meta/optional", null));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, EndpointRunCounter.Get(run, "meta-optional"));
    }

    [Fact]
    public async Task InheritedClassAttribute_AppliesToDerivedController()
    {
        var run = NewRun();
        await using var app = await StartAppAsync(run);
        var client = app.GetTestClient();

        var first = await client.SendAsync(Http.Post("/inherited/create", "k1"));
        var second = await client.SendAsync(Http.Post("/inherited/create", "k1"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, EndpointRunCounter.Get(run, "inherited-create"));
    }

    [Fact]
    public void IdempotentAttribute_RequireKeyGetter_DefaultsToFalse_ButMetadataIsNull()
    {
        var attribute = new IdempotentAttribute();

        Assert.False(attribute.RequireKey);
        Assert.Null(((IIdempotencyMetadata)attribute).RequireKey);

        attribute.RequireKey = true;

        Assert.True(((IIdempotencyMetadata)attribute).RequireKey);
    }

    private static string NewRun() => Guid.NewGuid().ToString("N");

    /// <summary>Builds an isolated host with idempotent group, minimal and controller endpoints.</summary>
    private static async Task<WebApplication> StartAppAsync(string run, Action<IdempotencyOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddIdempotency(configure);
        var counter = new EndpointRunCounter(run);
        builder.Services.AddSingleton(counter);
        builder.Services.AddControllers().AddApplicationPart(typeof(EndpointMetadataTests).Assembly);

        var app = builder.Build();
        app.UseIdempotency();

        var g = app.MapGroup("/g").RequireIdempotency(requireKey: true);
        g.MapPost("/a", () => Results.Ok(new { n = counter.Increment("g-a") }));
        g.MapPost("/b", () => Results.Ok(new { n = counter.Increment("g-b") })).RequireIdempotency();
        g.MapPost("/c", () => Results.Ok(new { n = counter.Increment("g-c") })).RequireIdempotency(requireKey: false);
        g.MapGet("/a", () => Results.Ok(new { n = counter.Increment("g-get-a") }));

        app.MapControllers();
        await app.StartAsync();
        return app;
    }
}

/// <summary>Counts handler executions per run so that parallel tests do not share counters.</summary>
public sealed class EndpointRunCounter(string run)
{
    private static readonly ConcurrentDictionary<string, int> Counts = new();

    /// <summary>Increments the named counter for this run and returns the new value.</summary>
    public int Increment(string name) => Counts.AddOrUpdate(Key(run, name), 1, (_, v) => v + 1);

    /// <summary>Reads the named counter for a run.</summary>
    public static int Get(string run, string name) => Counts.TryGetValue(Key(run, name), out var v) ? v : 0;

    private static string Key(string run, string name) => $"{run}:{name}";
}

[ApiController]
[Route("meta")]
[Idempotent(RequireKey = true)]
public sealed class MetaController(EndpointRunCounter counter) : ControllerBase
{
    [HttpPost("inherit")]
    public IActionResult Inherit() => Ok(new { n = counter.Increment("meta-inherit") });

    [HttpPost("plain")]
    [Idempotent]
    public IActionResult Plain() => Ok(new { n = counter.Increment("meta-plain") });

    [HttpPost("optional")]
    [Idempotent(RequireKey = false)]
    public IActionResult Optional() => Ok(new { n = counter.Increment("meta-optional") });
}

[Idempotent]
public abstract class IdempotentBaseController(EndpointRunCounter counter) : ControllerBase
{
    [HttpPost("create")]
    public IActionResult Create() => Ok(new { n = counter.Increment("inherited-create") });
}

[ApiController]
[Route("inherited")]
public sealed class InheritedMetaController(EndpointRunCounter counter) : IdempotentBaseController(counter);
