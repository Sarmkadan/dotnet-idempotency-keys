namespace DotnetIdempotencyKeys;

/// <summary>Lifecycle state of an idempotency key.</summary>
public enum IdempotencyStatus
{
    /// <summary>The first request with this key is still executing.</summary>
    InProgress = 0,

    /// <summary>The request finished and its response is cached for replay.</summary>
    Completed = 1,
}

/// <summary>A stored idempotency key with its request fingerprint and, once completed, the cached response.</summary>
/// <param name="Key">The client-supplied idempotency key.</param>
/// <param name="Fingerprint">Hash of the request method, path and body.</param>
/// <param name="Status">Current lifecycle state.</param>
/// <param name="CreatedAt">When the key was first seen.</param>
/// <param name="ExpiresAt">When the record (or the in-flight lock) stops being honoured.</param>
/// <param name="Response">The cached response, present when <paramref name="Status"/> is completed.</param>
public sealed record IdempotencyRecord(
    string Key,
    string Fingerprint,
    IdempotencyStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    CachedResponse? Response)
{
    /// <summary>Returns whether the record is no longer valid at <paramref name="now"/>.</summary>
    /// <param name="now">The current time.</param>
    public bool IsExpired(DateTimeOffset now) => ExpiresAt <= now;
}

/// <summary>A response captured for byte-for-byte replay.</summary>
/// <param name="StatusCode">The HTTP status code.</param>
/// <param name="Headers">Allowlisted response headers. Stores return a case-insensitive dictionary, so lookups by any casing of a header name succeed.</param>
/// <param name="Body">The raw response body.</param>
public sealed record CachedResponse(int StatusCode, IReadOnlyDictionary<string, string[]> Headers, byte[] Body);
