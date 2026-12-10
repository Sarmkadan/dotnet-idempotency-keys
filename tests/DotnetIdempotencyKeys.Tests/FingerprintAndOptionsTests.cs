using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DotnetIdempotencyKeys.Tests;

public class FingerprintAndOptionsTests
{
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
