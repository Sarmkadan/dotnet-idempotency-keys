using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace DotnetIdempotencyKeys.Tests;

// Keeps the README's options table and quick start executable: they fail when the code drifts from the documentation.
public sealed class ReadmeTests : IDisposable
{
    private static readonly int[] DefaultNonCacheableStatusCodes = [408, 425, 429];
    private static readonly string[] DefaultMethods = ["PATCH", "POST"];
    private static readonly string[] DefaultReplayHeaders =
    [
        "Cache-Control", "Content-Encoding", "Content-Language", "Content-Type", "ETag", "Last-Modified", "Location", "Vary",
    ];

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"readme-quickstart-{Guid.NewGuid():N}.db");
    private WebApplication? _app;

    [Fact]
    public void OptionsDefaults_MatchReadmeTable()
    {
        var options = new IdempotencyOptions();

        Assert.Equal("Idempotency-Key", options.HeaderName);
        Assert.Equal("Idempotent-Replayed", options.ReplayedHeaderName);
        Assert.Equal(TimeSpan.FromHours(24), options.Ttl);
        Assert.Equal(TimeSpan.FromMinutes(1), options.InFlightTimeout);
        Assert.Equal(255, options.MaxKeyLength);
        Assert.Equal(1024 * 1024, options.MaxResponseBodyBytes);
        Assert.False(options.RequireKey);
        Assert.False(options.CacheServerErrors);
        Assert.Equal(DefaultNonCacheableStatusCodes, options.NonCacheableStatusCodes.Order());
        Assert.Equal(DefaultMethods, options.Methods.Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(DefaultReplayHeaders, options.ReplayHeaders.Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(TimeSpan.FromMinutes(5), options.CleanupInterval);
    }

    [Fact]
    public void OptionsTable_ListsExactlyThePublicProperties()
    {
        var properties = typeof(IdempotencyOptions)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
        var rows = ReadOptionsTableRows(FindReadme());

        Assert.Empty(properties.Except(rows, StringComparer.Ordinal));
        Assert.Empty(rows.Except(properties, StringComparer.Ordinal));
    }

    [Fact]
    public async Task QuickStart_Program_RunsEndToEnd()
    {
        var builder = WebApplication.CreateBuilder(Array.Empty<string>());
        builder.WebHost.UseTestServer();

        builder.Services.AddIdempotency(o =>
        {
            o.Ttl = TimeSpan.FromHours(24);
            o.InFlightTimeout = TimeSpan.FromMinutes(1);
            o.MaxResponseBodyBytes = 256 * 1024;
            o.ReplayHeaders.Add("X-Request-Cost");
        });
        builder.Services.AddSqliteIdempotencyStore($"Data Source={_dbPath}");

        _app = builder.Build();
        _app.UseIdempotency();

        _app.MapPost("/orders", (Order order) => Results.Created($"/orders/{order.Id}", order))
            .RequireIdempotency();

        _app.MapPost("/payments", [Idempotent(RequireKey = true)] (Payment p) => Results.Ok(p));

        await _app.StartAsync();
        var server = (TestServer)_app.Services.GetRequiredService<IServer>();
        using var client = server.CreateClient();

        const string body = """{"id":"order-1","quantity":2}""";
        using var first = await PostJsonAsync(client, "/orders", body, key: "quick-start-1");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.False(first.Headers.Contains("Idempotent-Replayed"));

        using var second = await PostJsonAsync(client, "/orders", body, key: "quick-start-1");
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());

        using var payment = await PostJsonAsync(client, "/payments", """{"id":"pay-1","amount":10}""", key: null);
        Assert.Equal(HttpStatusCode.BadRequest, payment.StatusCode);
    }

    public void Dispose()
    {
        if (_app is not null)
        {
            _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _app = null;
        }

        // WAL mode (the store default) leaves -wal and -shm sidecar files next to the database.
        File.Delete(_dbPath);
        File.Delete(_dbPath + "-wal");
        File.Delete(_dbPath + "-shm");
    }

    private static async Task<HttpResponseMessage> PostJsonAsync(HttpClient client, string path, string body, string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return await client.SendAsync(request);
    }

    private static HashSet<string> ReadOptionsTableRows(string readmePath) =>
        File.ReadLines(readmePath)
            .Where(line => line.StartsWith("| `", StringComparison.Ordinal))
            .Select(line => line.Split('`')[1])
            .ToHashSet(StringComparer.Ordinal);

    private static string FindReadme()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var readme = Path.Combine(dir.FullName, "README.md");
            if (File.Exists(readme) && Directory.EnumerateFiles(dir.FullName, "*.slnx").Any())
            {
                return readme;
            }
        }

        throw new FileNotFoundException("README.md next to a .slnx file was not found above " + AppContext.BaseDirectory);
    }

    public sealed record Order(string Id, int Quantity);

    public sealed record Payment(string Id, decimal Amount);
}
