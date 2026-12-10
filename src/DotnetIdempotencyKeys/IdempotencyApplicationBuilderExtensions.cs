using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DotnetIdempotencyKeys;

/// <summary>Pipeline and endpoint extensions for idempotency handling.</summary>
public static class IdempotencyApplicationBuilderExtensions
{
    /// <summary>
    /// Adds <see cref="IdempotencyMiddleware"/>. Place it after routing and authentication so endpoint
    /// metadata is available.
    /// </summary>
    /// <param name="app">The application builder.</param>
    public static IApplicationBuilder UseIdempotency(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<IdempotencyMiddleware>();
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
