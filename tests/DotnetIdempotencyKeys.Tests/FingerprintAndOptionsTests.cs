using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DotnetIdempotencyKeys.Tests;

public class FingerprintAndOptionsTests
{
    [Fact]
    public void DefaultReplayHeaders_ContainContentEncodingAndVary()
    {
        var options = new IdempotencyOptions();

        Assert.Contains("content-encoding", options.ReplayHeaders);
        Assert.Contains("VARY", options.ReplayHeaders);
    }

    [Fact]
    public async Task CanonicalJson_IgnoresPropertyOrderAndWhitespace()
    {
        var compact = await FingerprintAsync("""{"a":1,"b":{"x":true,"y":null}}""", FingerprintMode.CanonicalJson);
        var reformatted = await FingerprintAsync(
            """
            {
              "b" : { "y" : null,
                      "x" : true },
              "a": 1
            }
            """,
            FingerprintMode.CanonicalJson);

        Assert.Equal(compact, reformatted);
    }

    [Fact]
    public async Task Raw_StillTreatsReorderedJsonAsDifferent()
    {
        var first = await FingerprintAsync("""{"a":1,"b":2}""", FingerprintMode.Raw);
        var reordered = await FingerprintAsync("""{"b":2,"a":1}""", FingerprintMode.Raw);

        Assert.NotEqual(first, reordered);
    }

    [Fact]
    public async Task CanonicalJson_ArrayOrderStillMatters()
    {
        var ascending = await FingerprintAsync("""{"items":[1,2,3]}""", FingerprintMode.CanonicalJson);
        var descending = await FingerprintAsync("""{"items":[3,2,1]}""", FingerprintMode.CanonicalJson);

        Assert.NotEqual(ascending, descending);
    }

    [Fact]
    public async Task CanonicalJson_NestedArrays_KeepOrderButSortObjectsInside()
    {
        var baseline = await FingerprintAsync("""{"rows":[[1,2],[3,4]]}""", FingerprintMode.CanonicalJson);
        var swappedRows = await FingerprintAsync("""{"rows":[[3,4],[1,2]]}""", FingerprintMode.CanonicalJson);
        var swappedInner = await FingerprintAsync("""{"rows":[[2,1],[3,4]]}""", FingerprintMode.CanonicalJson);
        var objectsInArray = await FingerprintAsync("""{"lines":[{"sku":"a","qty":1}]}""", FingerprintMode.CanonicalJson);
        var objectsInArrayReordered = await FingerprintAsync("""{"lines":[{"qty":1,"sku":"a"}]}""", FingerprintMode.CanonicalJson);

        Assert.NotEqual(baseline, swappedRows);
        Assert.NotEqual(baseline, swappedInner);
        Assert.Equal(objectsInArray, objectsInArrayReordered);
    }

    [Fact]
    public async Task CanonicalJson_NumbersAreHashedAsWritten()
    {
        var integer = await FingerprintAsync("""{"amount":1}""", FingerprintMode.CanonicalJson);
        var decimalForm = await FingerprintAsync("""{"amount":1.0}""", FingerprintMode.CanonicalJson);

        Assert.NotEqual(integer, decimalForm);
    }

    [Fact]
    public async Task CanonicalJson_InvalidJson_FallsBackToRaw()
    {
        const string invalid = """{"b":2,"a":1,}""";
        var canonical = await FingerprintAsync(invalid, FingerprintMode.CanonicalJson);
        var raw = await FingerprintAsync(invalid, FingerprintMode.Raw);
        var reordered = await FingerprintAsync("""{"a":1,"b":2,}""", FingerprintMode.CanonicalJson);

        Assert.Equal(raw, canonical);
        Assert.NotEqual(canonical, reordered);
    }

    [Fact]
    public async Task CanonicalJson_EmptyBody_FallsBackToRaw()
    {
        var canonical = await FingerprintAsync(string.Empty, FingerprintMode.CanonicalJson);
        var raw = await FingerprintAsync(string.Empty, FingerprintMode.Raw);

        Assert.Equal(raw, canonical);
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/x-www-form-urlencoded")]
    public async Task CanonicalJson_NonJsonContentType_IsHashedRaw(string contentType)
    {
        var first = await FingerprintAsync("""{"b":2,"a":1}""", FingerprintMode.CanonicalJson, contentType);
        var reordered = await FingerprintAsync("""{"a":1,"b":2}""", FingerprintMode.CanonicalJson, contentType);

        Assert.NotEqual(first, reordered);
    }

    [Fact]
    public async Task CanonicalJson_ContentTypeParameters_AreIgnoredForJsonDetection()
    {
        var plain = await FingerprintAsync("""{"b":2,"a":1}""", FingerprintMode.CanonicalJson, "application/json");
        var withCharset = await FingerprintAsync("""{"a":1,"b":2}""", FingerprintMode.CanonicalJson, "Application/JSON; charset=utf-8");

        Assert.Equal(plain, withCharset);
    }

    [Fact]
    public async Task FingerprintHeaders_ChangeTheFingerprintOnlyWhenListed()
    {
        var jsonUnlisted = await FingerprintAsync("""{"a":1}""", FingerprintMode.Raw, "application/json", headers: []);
        var textUnlisted = await FingerprintAsync("""{"a":1}""", FingerprintMode.Raw, "text/plain", headers: []);
        var jsonListed = await FingerprintAsync("""{"a":1}""", FingerprintMode.Raw, "application/json", headers: ["Content-Type"]);
        var textListed = await FingerprintAsync("""{"a":1}""", FingerprintMode.Raw, "text/plain", headers: ["content-type"]);

        Assert.Equal(jsonUnlisted, textUnlisted);
        Assert.NotEqual(jsonListed, textListed);
        Assert.NotEqual(jsonUnlisted, jsonListed);
    }

    [Fact]
    public async Task CanonicalJson_ReorderedRetry_IsReplayed()
    {
        using var factory = TestFactory.InMemory(o => o.FingerprintMode = FingerprintMode.CanonicalJson);
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/orders", "k1", """{"amount":1,"currency":"EUR"}"""));
        var retry = await client.SendAsync(Http.Post("/orders", "k1", """
            {
              "currency": "EUR",
              "amount": 1
            }
            """));

        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal(await first.Content.ReadAsByteArrayAsync(), await retry.Content.ReadAsByteArrayAsync());
        Assert.Equal("true", retry.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, factory.Effects.Get("orders"));
    }

    [Fact]
    public async Task Raw_ReorderedRetry_Returns422()
    {
        using var factory = TestFactory.InMemory();
        var client = factory.CreateClient();

        await client.SendAsync(Http.Post("/orders", "k1", """{"amount":1,"currency":"EUR"}"""));
        var retry = await client.SendAsync(Http.Post("/orders", "k1", """{"currency":"EUR","amount":1}"""));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, retry.StatusCode);
        Assert.Equal(1, factory.Effects.Get("orders"));
    }

    private static Task<string> FingerprintAsync(
        string body,
        FingerprintMode mode,
        string contentType = "application/json",
        string[]? headers = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/orders";
        context.Request.ContentType = contentType;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return RequestFingerprint.ComputeAsync(context.Request, mode, headers ?? [], CancellationToken.None);
    }

    [Fact]
    public void Compute_IsDeterministicAndCaseInsensitiveOnMethod()
    {
        Assert.Equal(RequestFingerprint.Compute("post", "/a", "x"u8), RequestFingerprint.Compute("POST", "/a", "x"u8));
    }

    [Theory]
    [InlineData("POST", "/a", "y")]
    [InlineData("PATCH", "/a", "x")]
    [InlineData("POST", "/b", "x")]
    [InlineData("POST", "/a?q=1", "x")]
    public void Compute_DiffersWhenAnyPartDiffers(string method, string path, string body)
    {
        var baseline = RequestFingerprint.Compute("POST", "/a", "x"u8);

        Assert.NotEqual(baseline, RequestFingerprint.Compute(method, path, System.Text.Encoding.UTF8.GetBytes(body)));
    }

    [Fact]
    public void Compute_SeparatesPathFromBody()
    {
        Assert.NotEqual(RequestFingerprint.Compute("POST", "/ab", "c"u8), RequestFingerprint.Compute("POST", "/a", "bc"u8));
    }

    [Fact]
    public void AddIdempotency_InvalidOptions_FailOnResolve()
    {
        var services = new ServiceCollection();
        services.AddIdempotency(o => o.Ttl = TimeSpan.Zero);
        using var provider = services.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IOptions<IdempotencyOptions>>().Value);
    }

    [Fact]
    public void AddSqliteIdempotencyStore_ReplacesInMemoryStore()
    {
        var services = new ServiceCollection();
        services.AddIdempotency();
        services.AddSqliteIdempotencyStore("Data Source=:memory:");
        using var provider = services.BuildServiceProvider();

        Assert.IsType<SqliteIdempotencyStore>(provider.GetRequiredService<IIdempotencyStore>());
    }

    [Fact]
    public void AddIdempotency_DefaultsToInMemoryStore()
    {
        var services = new ServiceCollection();
        services.AddIdempotency();
        using var provider = services.BuildServiceProvider();

        Assert.IsType<InMemoryIdempotencyStore>(provider.GetRequiredService<IIdempotencyStore>());
    }
}
