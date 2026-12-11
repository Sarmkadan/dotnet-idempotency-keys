using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace DotnetIdempotencyKeys.Tests;

public sealed class KeyValidationTests
{
    private static readonly string[] EmptyThenKey = ["", "b"];
    private static readonly string[] TwoKeys = ["a", "b"];

    [Fact]
    public async Task EmptyFirstValueFollowedByKey_Returns400()
    {
        var (status, calls) = await InvokeAsync(new StringValues(EmptyThenKey));

        Assert.Equal(StatusCodes.Status400BadRequest, status);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task TwoNonEmptyValues_Returns400()
    {
        var (status, calls) = await InvokeAsync(new StringValues(TwoKeys));

        Assert.Equal(StatusCodes.Status400BadRequest, status);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("a\tb")]
    [InlineData("a\u001b[31m")]
    [InlineData("ключ")]
    [InlineData("aé")]
    public async Task KeyWithInvalidCharacter_Returns400(string key)
    {
        var (status, calls) = await InvokeAsync(key);

        Assert.Equal(StatusCodes.Status400BadRequest, status);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("550e8400-e29b-41d4-a716-446655440000")]
    [InlineData("order 42/retry#1")]
    [InlineData("~!@$%^&*()_+")]
    public async Task PrintableAsciiKey_IsAccepted(string key)
    {
        var (status, calls) = await InvokeAsync(key);

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task KeyExactlyAtMaxLength_IsAccepted()
    {
        var (status, calls) = await InvokeAsync("abcdefgh", maxKeyLength: 8);

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task KeyOneOverMaxLength_Returns400()
    {
        var (status, calls) = await InvokeAsync("abcdefghi", maxKeyLength: 8);

        Assert.Equal(StatusCodes.Status400BadRequest, status);
        Assert.Equal(0, calls);
    }

    private static async Task<(int Status, int Calls)> InvokeAsync(string key, int maxKeyLength = 255) =>
        await InvokeAsync(new StringValues(key), maxKeyLength);

    private static async Task<(int Status, int Calls)> InvokeAsync(StringValues header, int maxKeyLength = 255)
    {
        var calls = 0;
        var options = new IdempotencyOptions { MaxKeyLength = maxKeyLength };
        var middleware = new IdempotencyMiddleware(
            _ =>
            {
                calls++;
                return Task.CompletedTask;
            },
            new InMemoryIdempotencyStore(),
            Options.Create(options),
            TimeProvider.System,
            NullLogger<IdempotencyMiddleware>.Instance);

        var context = new DefaultHttpContext
        {
            Request =
            {
                Method = HttpMethods.Post,
                Path = "/x",
                Body = new MemoryStream(),
            },
            Response = { Body = new MemoryStream() },
        };
        context.Request.Headers[options.HeaderName] = header;
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new IdempotentAttribute()),
            "t"));

        await middleware.InvokeAsync(context);

        return (context.Response.StatusCode, calls);
    }
}
