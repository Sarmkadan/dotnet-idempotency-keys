using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DotnetIdempotencyKeys;

/// <summary>Pipeline and endpoint extensions for idempotency handling.</summary>
public static class IdempotencyApplicationBuilderExtensions
{
    private const string MiddlewareRegisteredKey = "__DotnetIdempotencyKeys.MiddlewareRegistered";

    /// <summary>
    /// Adds <see cref="IdempotencyMiddleware"/>. Place it after routing and authentication so endpoint
    /// metadata is available.
    /// </summary>
    /// <param name="app">The application builder.</param>
    /// <exception cref="InvalidOperationException">
    /// <see cref="IIdempotencyStore"/> or <see cref="TimeProvider"/> is not registered; call
    /// <c>IServiceCollection.AddIdempotency()</c> before this method.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The middleware was already added to this pipeline (or to the parent pipeline of a branch created by
    /// <c>Map</c>). A second registration makes every keyed request return 409.
    /// </exception>
    public static IApplicationBuilder UseIdempotency(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        EnsureServicesRegistered(app.ApplicationServices);
        if (app.Properties.ContainsKey(MiddlewareRegisteredKey))
        {
            throw new InvalidOperationException("UseIdempotency() has already been called for this pipeline. Registering the middleware twice makes every keyed request return 409.");
        }

        app.Properties[MiddlewareRegisteredKey] = true;
        return app.UseMiddleware<IdempotencyMiddleware>();
    }

    private static void EnsureServicesRegistered(IServiceProvider services)
    {
        var isService = services.GetService<IServiceProviderIsService>();
        var registered = isService is not null
            ? isService.IsService(typeof(IIdempotencyStore)) && isService.IsService(typeof(TimeProvider))
            : services.GetService(typeof(IIdempotencyStore)) is not null && services.GetService(typeof(TimeProvider)) is not null;
        if (!registered)
        {
            throw new InvalidOperationException("Unable to find the required idempotency services. Call 'IServiceCollection.AddIdempotency()' in the application startup code before 'UseIdempotency()'.");
        }
    }

    /// <summary>Marks a minimal API endpoint (or group) as idempotent.</summary>
    /// <typeparam name="TBuilder">The endpoint convention builder type.</typeparam>
    /// <param name="builder">The endpoint builder.</param>
    /// <param name="requireKey">Whether a missing key yields 400; <c>null</c> uses the global option.</param>
    public static TBuilder RequireIdempotency<TBuilder>(this TBuilder builder, bool? requireKey = null)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(new IdempotencyMetadata(requireKey));
    }
}
