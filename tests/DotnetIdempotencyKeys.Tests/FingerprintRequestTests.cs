using System.Text;
using Microsoft.AspNetCore.Http;

namespace DotnetIdempotencyKeys.Tests;

public class FingerprintRequestTests
{
    [Fact]
    public async Task ComputeAsync_IncludesPathBase()
    {
        var v1 = await ComputeAsync(pathBase: "/v1", path: "/orders", body: "{}");
        var v2 = await ComputeAsync(pathBase: "/v2", path: "/orders", body: "{}");

        Assert.NotEqual(v1, v2);
    }

    [Fact]
    public async Task ComputeAsync_WithPathBase_EqualsComputeOverFullPath()
    {
        var fingerprint = await ComputeAsync(pathBase: "/v1", path: "/orders", query: "?x=1", body: "{}");

        Assert.Equal(RequestFingerprint.Compute("POST", "/v1/orders?x=1", "{}"u8), fingerprint);
    }

    [Fact]
    public async Task ComputeAsync_WithoutPathBase_IsUnchanged()
    {
        var fingerprint = await ComputeAsync(pathBase: "", path: "/orders", body: "{}");

        Assert.Equal(RequestFingerprint.Compute("POST", "/orders", "{}"u8), fingerprint);
    }

    [Fact]
    public async Task ComputeAsync_BodyAlreadyReadToEnd_HashesWholeBody()
    {
        var body = Encoding.UTF8.GetBytes("{\"amount\":10}");
        var context = CreateContext("", "/orders", "", body);
        context.Request.Body.Position = context.Request.Body.Length;

        var readToEnd = await RequestFingerprint.ComputeAsync(context.Request, CancellationToken.None);
        var fresh = await ComputeAsync(pathBase: "", path: "/orders", body: "{\"amount\":10}");
        var empty = await ComputeAsync(pathBase: "", path: "/orders", body: "");

        Assert.Equal(fresh, readToEnd);
        Assert.NotEqual(empty, readToEnd);
    }

    [Fact]
    public async Task ComputeAsync_LeavesBodyAtStart()
    {
        const string text = "{\"amount\":10}";
        var context = CreateContext("", "/orders", "", Encoding.UTF8.GetBytes(text));

        await RequestFingerprint.ComputeAsync(context.Request, CancellationToken.None);

        Assert.Equal(0, context.Request.Body.Position);
        using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
        Assert.Equal(text, await reader.ReadToEndAsync());
    }

    private static Task<string> ComputeAsync(string pathBase, string path, string body, string query = "") =>
        RequestFingerprint.ComputeAsync(
            CreateContext(pathBase, path, query, Encoding.UTF8.GetBytes(body)).Request,
            CancellationToken.None);

    private static DefaultHttpContext CreateContext(string pathBase, string path, string query, byte[] body)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.PathBase = pathBase;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        context.Request.Body = new MemoryStream(body);
        return context;
    }
}
