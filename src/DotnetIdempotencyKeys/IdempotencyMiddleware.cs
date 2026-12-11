using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DotnetIdempotencyKeys;

/// <summary>
/// Implements Stripe-style <c>Idempotency-Key</c> semantics for endpoints carrying <see cref="IIdempotencyMetadata"/>.
/// </summary>
public sealed partial class IdempotencyMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IIdempotencyStore _store;
    private readonly IdempotencyOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<IdempotencyMiddleware> _logger;

    /// <summary>Creates the middleware.</summary>
    /// <param name="next">The next delegate.</param>
    /// <param name="store">The key store.</param>
    /// <param name="options">The options.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger.</param>
    public IdempotencyMiddleware(
        RequestDelegate next,
        IIdempotencyStore store,
        IOptions<IdempotencyOptions> options,
        TimeProvider time,
        ILogger<IdempotencyMiddleware> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _next = next;
        _store = store;
        _options = options.Value;
        _options.Validate();
        _time = time;
        _logger = logger;
    }

    /// <summary>Processes a request.</summary>
    /// <param name="context">The HTTP context.</param>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var metadata = context.GetEndpoint()?.Metadata.GetMetadata<IIdempotencyMetadata>();
        if (metadata is null || !_options.Methods.Contains(context.Request.Method))
        {
            await _next(context);
            return;
        }

        var values = context.Request.Headers[_options.HeaderName];
        if (values.Count > 1)
        {
            await WriteProblemAsync(context, StatusCodes.Status400BadRequest, "Invalid idempotency key",
                $"Exactly one '{_options.HeaderName}' header value is allowed.");
            return;
        }

        if (values.Count == 0 || string.IsNullOrEmpty(values[0]))
        {
            if (metadata.RequireKey ?? _options.RequireKey)
            {
                await WriteProblemAsync(context, StatusCodes.Status400BadRequest, "Missing idempotency key",
                    $"The '{_options.HeaderName}' header is required for this endpoint.");
                return;
            }

            await _next(context);
            return;
        }

        var key = values[0]!;
        if (key.Length > _options.MaxKeyLength)
        {
            await WriteProblemAsync(context, StatusCodes.Status400BadRequest, "Invalid idempotency key",
                $"The idempotency key must be at most {_options.MaxKeyLength} characters.");
            return;
        }

        foreach (var c in key)
        {
            if (c < 0x20 || c > 0x7E)
            {
                await WriteProblemAsync(context, StatusCodes.Status400BadRequest, "Invalid idempotency key",
                    "The idempotency key may contain only printable ASCII characters.");
                return;
            }
        }

        var fingerprint = await RequestFingerprint.ComputeAsync(
            context.Request, _options.FingerprintMode, _options.FingerprintHeaders, context.RequestAborted);
        var begin = await _store.TryBeginAsync(key, fingerprint, _time.GetUtcNow(), _options.InFlightTimeout, context.RequestAborted);
        switch (begin.Outcome)
        {
            case BeginOutcome.FingerprintMismatch:
                var mismatchKeyId = KeyLogToken.From(key);
                LogMismatch(_logger, mismatchKeyId);
                await WriteProblemAsync(context, StatusCodes.Status422UnprocessableEntity, "Idempotency key reused",
                    "This idempotency key was already used with a different request payload.");
                return;
            case BeginOutcome.InProgress:
                context.Response.Headers.RetryAfter = "1";
                await WriteProblemAsync(context, StatusCodes.Status409Conflict, "Request in progress",
                    "A request with this idempotency key is still being processed.");
                return;
            case BeginOutcome.Completed:
                var replayKeyId = KeyLogToken.From(key);
                LogReplay(_logger, replayKeyId);
                await ReplayAsync(context, begin.Existing!.Response!);
                return;
            default:
                await ExecuteAsync(context, key, begin.LockToken);
                return;
        }
    }

    private async Task ExecuteAsync(HttpContext context, string key, string? lockToken)
    {
        var originalBody = context.Response.Body;
        using var capture = new CaptureStream(originalBody, _options.MaxResponseBodyBytes);
        context.Response.Body = capture;
        var completed = false;
        try
        {
            await _next(context);

            var status = context.Response.StatusCode;
            if (capture.Overflowed || (status >= 500 && !_options.CacheServerErrors) || _options.NonCacheableStatusCodes.Contains(status) || context.RequestAborted.IsCancellationRequested)
            {
                return;
            }

            var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in context.Response.Headers)
            {
                if (_options.ReplayHeaders.Contains(header.Key))
                {
                    headers[header.Key] = header.Value.Where(v => v is not null).Select(v => v!).ToArray();
                }
            }

            var response = new CachedResponse(status, headers, capture.Captured);
            completed = await TryCompleteAsync(key, response, lockToken);
        }
        finally
        {
            context.Response.Body = originalBody;
            if (!completed)
            {
                await TryReleaseAsync(key, lockToken);
            }
        }
    }

    /// <summary>
    /// Stores the response. A store failure is logged rather than rethrown, because the response has already been
    /// written by then; the caller releases the key instead.
    /// </summary>
    private async Task<bool> TryCompleteAsync(string key, CachedResponse response, string? lockToken)
    {
        try
        {
            await _store.CompleteAsync(key, response, ExpiryMath.Add(_time.GetUtcNow(), _options.Ttl), lockToken, CancellationToken.None);
            return true;
        }
        catch (Exception exception)
        {
            LogCompleteFailed(_logger, exception);
            return false;
        }
    }

    private async Task TryReleaseAsync(string key, string? lockToken)
    {
        try
        {
            await _store.ReleaseAsync(key, lockToken, CancellationToken.None);
        }
        catch (Exception exception)
        {
            LogReleaseFailed(_logger, exception);
        }
    }

    private async Task ReplayAsync(HttpContext context, CachedResponse cached)
    {
        context.Response.StatusCode = cached.StatusCode;
        foreach (var (name, value) in cached.Headers)
        {
            context.Response.Headers[name] = value;
        }

        context.Response.Headers[_options.ReplayedHeaderName] = "true";
        context.Response.ContentLength = cached.Body.Length;
        if (cached.Body.Length > 0)
        {
            await context.Response.Body.WriteAsync(cached.Body, context.RequestAborted);
        }
    }

    private static async Task WriteProblemAsync(HttpContext context, int status, string title, string detail)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";
        var payload = new Dictionary<string, object>
        {
            ["type"] = $"https://httpstatuses.io/{status}",
            ["title"] = title,
            ["status"] = status,
            ["detail"] = detail,
        };
        await JsonSerializer.SerializeAsync(context.Response.Body, payload, cancellationToken: context.RequestAborted);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Idempotency key {KeyId} reused with a different payload")]
    private static partial void LogMismatch(ILogger logger, string keyId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Replaying cached response for idempotency key {KeyId}")]
    private static partial void LogReplay(ILogger logger, string keyId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to store idempotent response; the key was released")]
    private static partial void LogCompleteFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to release idempotency key")]
    private static partial void LogReleaseFailed(ILogger logger, Exception exception);
}
