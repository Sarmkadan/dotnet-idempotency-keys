using DotnetIdempotencyKeys.TestApp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DotnetIdempotencyKeys.Tests;

public sealed class TestFactory(Action<IServiceCollection>? configure = null) : WebApplicationFactory<Program>
{
    public SideEffects Effects => Services.GetRequiredService<SideEffects>();

    public IIdempotencyStore Store => Services.GetRequiredService<IIdempotencyStore>();

    public static TestFactory InMemory(Action<IdempotencyOptions>? options = null) =>
        new(s => s.Configure<IdempotencyOptions>(o => options?.Invoke(o)));

    public static TestFactory Sqlite(Action<IdempotencyOptions>? options = null) =>
        new(s =>
        {
            s.AddSqliteIdempotencyStore("Data Source=:memory:");
            s.Configure<IdempotencyOptions>(o => options?.Invoke(o));
        });

    public static TestFactory WithClock(ManualClock clock, Action<IdempotencyOptions>? options = null) =>
        new(s =>
        {
            s.RemoveAll<TimeProvider>();
            s.AddSingleton<TimeProvider>(clock);
            s.Configure<IdempotencyOptions>(o => options?.Invoke(o));
        });

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureTestServices(s => configure?.Invoke(s));
    }
}

public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
