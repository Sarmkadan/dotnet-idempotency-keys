using System.IO.Compression;
using System.Text;
using DotnetIdempotencyKeys;
using DotnetIdempotencyKeys.TestApp;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddIdempotency();
builder.Services.AddSingleton<SideEffects>();
builder.Services.AddControllers();

var app = builder.Build();
app.UseExceptionHandler(errorApp => errorApp.Run(ctx =>
{
    ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
    return Task.CompletedTask;
}));
app.UseIdempotency();

app.MapPost("/orders", async (HttpRequest request, SideEffects effects, HttpResponse response) =>
{
    using var reader = new StreamReader(request.Body);
    var body = await reader.ReadToEndAsync();
    var id = effects.Increment("orders");
    response.Headers["X-Not-Allowlisted"] = $"value-{id}";
    return Results.Created($"/orders/{id}", new { id, echo = body });
}).RequireIdempotency();

app.MapPost("/echo", async (HttpRequest request, SideEffects effects) =>
{
    effects.Increment("echo");
    using var buffer = new MemoryStream();
    await request.Body.CopyToAsync(buffer);
    return Results.Bytes(buffer.ToArray(), "application/octet-stream");
}).RequireIdempotency();

app.MapPost("/strict", (SideEffects effects) => Results.Ok(new { n = effects.Increment("strict") }))
    .RequireIdempotency(requireKey: true);

app.MapPost("/attribute", [Idempotent] (SideEffects effects) => Results.Ok(new { n = effects.Increment("attribute") }));

app.MapPost("/slow", async (SideEffects effects) =>
{
    effects.Increment("slow-started");
    await effects.Gate.Task;
    return Results.Ok(new { n = effects.Increment("slow") });
}).RequireIdempotency();

app.MapPost("/held", async (SideEffects effects) =>
{
    var n = effects.Increment("held");
    if (effects.Holds.TryDequeue(out var hold))
    {
        hold.Entered.SetResult();
        await hold.Release.Task;
    }

    return Results.Ok(new { n });
}).RequireIdempotency();

app.MapPost("/throws", (SideEffects effects) =>
{
    effects.Increment("throws");
    throw new InvalidOperationException("boom");
}).RequireIdempotency();

app.MapPost("/canceled", (SideEffects effects) =>
{
    effects.Increment("canceled");
    throw new OperationCanceledException("client went away");
}).RequireIdempotency();

app.MapPost("/server-error", (SideEffects effects) =>
    Results.Problem(statusCode: 503, title: $"down {effects.Increment("server-error")}")).RequireIdempotency();

app.MapPost("/throttled", (SideEffects effects) => effects.Increment("throttled") == 1 ? Results.StatusCode(429) : Results.Ok(new { ok = true })).RequireIdempotency();

app.MapPost("/big", (SideEffects effects) =>
{
    effects.Increment("big");
    return Results.Text(new string('x', 4096));
}).RequireIdempotency();

app.MapPost("/binary", (SideEffects effects) =>
{
    var n = effects.Increment("binary");
    var bytes = Enumerable.Range(0, 256).Select(i => (byte)((i + n) % 256)).ToArray();
    return Results.Bytes(bytes, "application/octet-stream");
}).RequireIdempotency();

app.MapPost("/gzip", (SideEffects effects, HttpResponse response) =>
{
    var n = effects.Increment("gzip");
    using var buffer = new MemoryStream();
    using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
    {
        gzip.Write(Encoding.UTF8.GetBytes($"{{\"n\":{n}}}"));
    }

    response.Headers.ContentEncoding = "gzip";
    response.Headers.Vary = "Accept-Encoding";
    return Results.Bytes(buffer.ToArray(), "application/json");
}).RequireIdempotency();

app.MapPost("/empty-204", (SideEffects effects) =>
{
    effects.Increment("empty-204");
    return Results.NoContent();
}).RequireIdempotency();

app.MapPost("/multi-value", (SideEffects effects, HttpResponse response) =>
{
    effects.Increment("multi-value");
    response.Headers.Append("X-Multi-Value", "first");
    response.Headers.Append("X-Multi-Value", "second");
    return Results.Ok(new { ok = true });
}).RequireIdempotency();

app.MapPost("/sized/{bytes:int}", (int bytes, SideEffects effects) =>
{
    effects.Increment("sized");
    return Results.Bytes(Enumerable.Range(0, bytes).Select(i => (byte)(i % 256)).ToArray(), "application/octet-stream");
}).RequireIdempotency();

app.MapPost("/body-writer", async (SideEffects effects, HttpResponse response) =>
{
    var n = effects.Increment("body-writer");
    response.ContentType = "text/plain";
    await response.BodyWriter.WriteAsync(Encoding.UTF8.GetBytes($"part-1-{n};"));
    await response.BodyWriter.FlushAsync();
    await response.BodyWriter.WriteAsync(Encoding.UTF8.GetBytes("part-2"));
}).RequireIdempotency();

app.MapPost("/start-flush", async (SideEffects effects, HttpResponse response) =>
{
    var n = effects.Increment("start-flush");
    response.ContentType = "text/plain";
    await response.StartAsync();
    await response.WriteAsync($"head-{n};");
    await response.Body.FlushAsync();
    await response.WriteAsync("tail");
}).RequireIdempotency();

app.MapPost("/plain", (SideEffects effects) => Results.Ok(new { n = effects.Increment("plain") }));

app.MapPut("/put", (SideEffects effects) => Results.Ok(new { n = effects.Increment("put") })).RequireIdempotency();

app.MapControllers();

app.Run();

/// <summary>Entry point marker for WebApplicationFactory.</summary>
public partial class Program;
