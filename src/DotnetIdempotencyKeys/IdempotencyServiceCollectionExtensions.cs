using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DotnetIdempotencyKeys;

/// <summary>Registers idempotency services.</summary>
public static class IdempotencyServiceCollectionExtensions
{
    /// <summary>
    /// Adds idempotency-key handling with an in-memory store (unless another store is registered) and the
    /// background cleanup service.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional options callback.</param>
    public static IServiceCollection AddIdempotency(this IServiceCollection services, Action<IdempotencyOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var builder = services.AddOptions<IdempotencyOptions>();
        if (configure is not null)
        {
            builder.Configure(configure);
        }

        builder.Validate(o =>
        {
            o.Validate();
            return true;
        });
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, IdempotencyCleanupService>());
        return services;
    }

    /// <summary>Replaces the idempotency store with <see cref="SqliteIdempotencyStore"/>.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The SQLite connection string.</param>
    /// <param name="tableName">The table name.</param>
    public static IServiceCollection AddSqliteIdempotencyStore(this IServiceCollection services, string connectionString, string tableName = "idempotency_keys")
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        services.RemoveAll<IIdempotencyStore>();
        services.AddSingleton<IIdempotencyStore>(_ => new SqliteIdempotencyStore(connectionString, tableName));
        return services;
    }

    /// <summary>Replaces the idempotency store with <see cref="SqliteIdempotencyStore"/> configured by <paramref name="configure"/>.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The SQLite connection string.</param>
    /// <param name="tableName">The table name.</param>
    /// <param name="configure">Callback that sets the busy timeout and write-ahead-logging options.</param>
    public static IServiceCollection AddSqliteIdempotencyStore(this IServiceCollection services, string connectionString, string tableName, Action<SqliteIdempotencyStoreOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new SqliteIdempotencyStoreOptions();
        configure(options);
        services.RemoveAll<IIdempotencyStore>();
        services.AddSingleton<IIdempotencyStore>(_ => new SqliteIdempotencyStore(connectionString, tableName, options));
        return services;
    }
}
