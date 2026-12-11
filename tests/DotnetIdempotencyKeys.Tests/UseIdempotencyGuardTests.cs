using System.Net;
using DotnetIdempotencyKeys.TestApp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace DotnetIdempotencyKeys.Tests;

public sealed class UseIdempotencyGuardTests
{
    private static WebApplicationBuilder NewBuilder()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        return builder;
    }

    [Fact]
    public void WithoutAddIdempotency_ThrowsHelpfulMessage()
    {
        using var app = NewBuilder().Build();

        var ex = Assert.Throws<InvalidOperationException>(() => app.UseIdempotency());

        Assert.Contains("AddIdempotency", ex.Message);
    }

    [Fact]
    public void OnlySqliteStoreRegistered_ThrowsHelpfulMessage()
    {
        var builder = NewBuilder();
        builder.Services.AddSqliteIdempotencyStore("Data Source=:memory:");
        using var app = builder.Build();

        var ex = Assert.Throws<InvalidOperationException>(() => app.UseIdempotency());

        Assert.Contains("AddIdempotency", ex.Message);
    }

    [Fact]
    public void CalledTwice_Throws()
    {
        var builder = NewBuilder();
        builder.Services.AddIdempotency();
        using var app = builder.Build();
        app.UseIdempotency();

        var ex = Assert.Throws<InvalidOperationException>(() => app.UseIdempotency());

        Assert.Contains("already been called", ex.Message);
    }

    [Fact]
    public void CalledOnParentAndInMapBranch_Throws()
    {
        var builder = NewBuilder();
        builder.Services.AddIdempotency();
        using var app = builder.Build();
        app.UseIdempotency();

        var ex = Assert.Throws<InvalidOperationException>(() => app.Map("/branch", branch => branch.UseIdempotency()));

        Assert.Contains("already been called", ex.Message);
    }

    [Fact]
    public async Task CalledOnce_Works()
    {
        var builder = NewBuilder();
        builder.Services.AddIdempotency();
        builder.Services.AddSingleton<SideEffects>();
        await using var app = builder.Build();
        app.UseIdempotency();
        app.MapPost("/orders", (SideEffects effects) => Results.Ok(new { n = effects.Increment("orders") }))
            .RequireIdempotency();
        await app.StartAsync();
        var client = app.GetTestClient();

        var first = await client.SendAsync(Http.Post("/orders", "k1"));
        var second = await client.SendAsync(Http.Post("/orders", "k1"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, app.Services.GetRequiredService<SideEffects>().Get("orders"));
    }

    [Fact]
    public void NullApp_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => ((IApplicationBuilder)null!).UseIdempotency());
    }
}
