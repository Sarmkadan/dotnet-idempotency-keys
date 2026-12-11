using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DotnetIdempotencyKeys.Tests;

/// <summary>
/// Runs the middleware on a real Kestrel socket, where HTTP/1.1 framing is enforced. TestServer does not validate
/// Content-Length against the body or reject a body on 204, so these checks run over the wire.
/// </summary>
public sealed class KestrelSmokeTests
{
    private const int BigBodyBytes = 200 * 1024;

    [Fact]
    public async Task Replay_HasContentLengthMatchingBody_AndSingleContentType()
    {
        await using var host = await SmokeApp.StartAsync();
        var key = NewKey();

        var first = await host.Client.SendAsync(Http.Post("/ok", key));
        var second = await host.Client.SendAsync(Http.Post("/ok", key));

        Assert.Equal(await first.Content.ReadAsByteArrayAsync(), await second.Content.ReadAsByteArrayAsync());
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        AssertWellFramed(second, expectedBody: null);
        Assert.Equal(1, host.Executions.Value);
    }

    [Fact]
    public async Task Replay_204_NoBody_NoError()
    {
        await using var host = await SmokeApp.StartAsync();
        var key = NewKey();

        var first = await host.Client.SendAsync(Http.Post("/nocontent", key));
        var second = await host.Client.SendAsync(Http.Post("/nocontent", key));

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        Assert.Empty(await second.Content.ReadAsByteArrayAsync());
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, host.Executions.Value);
    }

    [Fact]
    public async Task Replay_201_KeepsLocationHeader()
    {
        await using var host = await SmokeApp.StartAsync();
        var key = NewKey();

        var first = await host.Client.SendAsync(Http.Post("/created", key));
        var second = await host.Client.SendAsync(Http.Post("/created", key));

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.NotNull(first.Headers.Location);
        Assert.NotNull(second.Headers.Location);
        Assert.Equal(first.Headers.Location!.OriginalString, second.Headers.Location!.OriginalString);
        Assert.Equal("/orders/1", second.Headers.Location.OriginalString);
        AssertWellFramed(second, expectedBody: null);
        Assert.Equal(1, host.Executions.Value);
    }

    [Fact]
    public async Task Replay_BigBody_ByteIdentical()
    {
        await using var host = await SmokeApp.StartAsync();
        var key = NewKey();

        var first = await host.Client.SendAsync(Http.Post("/big", key));
        var firstBody = await first.Content.ReadAsByteArrayAsync();
        var second = await host.Client.SendAsync(Http.Post("/big", key));
        var secondBody = await second.Content.ReadAsByteArrayAsync();

        Assert.Equal(BigBodyBytes, firstBody.Length);
        AssertWellFramed(second, expectedBody: firstBody);
        Assert.Equal(SHA256.HashData(firstBody), SHA256.HashData(secondBody));
        Assert.Equal(1, host.Executions.Value);
    }

    [Fact]
    public async Task Replay_EmptyBody_ContentLengthZero()
    {
        await using var host = await SmokeApp.StartAsync();
        var key = NewKey();

        var first = await host.Client.SendAsync(Http.Post("/empty", key));
        var second = await host.Client.SendAsync(Http.Post("/empty", key));

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(0L, second.Content.Headers.ContentLength);
        Assert.Empty(await second.Content.ReadAsByteArrayAsync());
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, host.Executions.Value);
    }

    [Fact]
    public async Task ParallelDuplicates_OverRealSockets_ExactlyOneExecutes()
    {
        await using var host = await SmokeApp.StartAsync();
        var key = NewKey();

        var responses = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => host.Client.SendAsync(Http.Post("/slow", key))));

        try
        {
            Assert.Equal(1, host.Executions.Value);
            Assert.All(responses, r => Assert.True(
                r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict,
                $"Unexpected status {(int)r.StatusCode}."));

            var executed = responses.Count(r => r.StatusCode == HttpStatusCode.OK && !r.Headers.Contains("Idempotent-Replayed"));
            Assert.Equal(1, executed);
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [Fact]
    public async Task ClientAbort_MidRequest_ReleasesKey()
    {
        await using var host = await SmokeApp.StartAsync();
        var key = NewKey();
        using var cts = new CancellationTokenSource();

        var send = host.Client.SendAsync(Http.Post("/hang", key), cts.Token);
        await host.HangEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(await host.Store.GetAsync(key));

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);

        var clock = Stopwatch.StartNew();
        while (await host.Store.GetAsync(key) is not null)
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(2))
            {
                Assert.Fail("Idempotency key is still held 2 s after the client aborted the request.");
            }

            await Task.Delay(25);
        }
    }

    private static string NewKey() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// Checks the framing of a response as HttpClient parsed it from the wire: a Content-Length equal to the body
    /// length, no chunked transfer, exactly one Content-Type, and (when given) the expected body bytes.
    /// </summary>
    private static void AssertWellFramed(HttpResponseMessage response, byte[]? expectedBody)
    {
        var body = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        if (expectedBody is not null)
        {
            Assert.Equal(SHA256.HashData(expectedBody), SHA256.HashData(body));
        }

        Assert.False(response.Headers.TransferEncodingChunked ?? false);
        Assert.Equal((long)body.Length, response.Content.Headers.ContentLength);
        if (response.Content.Headers.ContentType is not null)
        {
            Assert.Single(response.Content.Headers.GetValues("Content-Type"));
        }
    }

    private sealed class Counter
    {
        private int _value;

        public int Increment() => Interlocked.Increment(ref _value);

        public int Value => Volatile.Read(ref _value);
    }

    private sealed class SmokeApp : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private SmokeApp(WebApplication app, HttpClient client, Counter executions, TaskCompletionSource hangEntered)
        {
            _app = app;
            _client = client;
            Executions = executions;
            HangEntered = hangEntered;
        }

        public HttpClient Client => _client;

        public Counter Executions { get; }

        public TaskCompletionSource HangEntered { get; }

        public IIdempotencyStore Store => _app.Services.GetRequiredService<IIdempotencyStore>();

        public static async Task<SmokeApp> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddIdempotency();

            var app = builder.Build();
            app.UseRouting();
            app.UseIdempotency();

            var executions = new Counter();
            var hangEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var payload = new byte[BigBodyBytes];
            new Random(20261211).NextBytes(payload);

            app.MapPost("/ok", () => Results.Ok(new { n = executions.Increment() })).RequireIdempotency();
            app.MapPost("/created", () =>
            {
                var n = executions.Increment();
                return Results.Created($"/orders/{n}", new { n });
            }).RequireIdempotency();
            app.MapPost("/nocontent", () =>
            {
                executions.Increment();
                return Results.NoContent();
            }).RequireIdempotency();
            app.MapPost("/big", () =>
            {
                executions.Increment();
                return Results.Bytes(payload, "application/octet-stream");
            }).RequireIdempotency();
            app.MapPost("/empty", () =>
            {
                executions.Increment();
                return Results.Ok();
            }).RequireIdempotency();
            app.MapPost("/slow", async () =>
            {
                executions.Increment();
                await Task.Delay(200);
                return Results.Ok(new { ok = true });
            }).RequireIdempotency();
            app.MapPost("/hang", async (HttpContext context) =>
            {
                executions.Increment();
                hangEntered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, context.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                    // The client went away; the middleware releases the key.
                }

                return Results.Ok(new { ok = true });
            }).RequireIdempotency();

            await app.StartAsync();

            var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            return new SmokeApp(app, client, executions, hangEntered);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }
}
