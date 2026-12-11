namespace DotnetIdempotencyKeys;

/// <summary>
/// Configures how <see cref="IdempotencyMiddleware"/> handles <c>Idempotency-Key</c> requests.
/// </summary>
public sealed class IdempotencyOptions
{
    /// <summary>Gets or sets the request header carrying the idempotency key.</summary>
    public string HeaderName { get; set; } = "Idempotency-Key";

    /// <summary>Gets or sets the header added to replayed responses.</summary>
    public string ReplayedHeaderName { get; set; } = "Idempotent-Replayed";

    /// <summary>Gets or sets how long a completed response is kept for replay.</summary>
    public TimeSpan Ttl { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Gets or sets how long an in-flight lock is honoured. After this period a crashed or hung request
    /// no longer blocks retries with the same key.
    /// </summary>
    public TimeSpan InFlightTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Gets or sets the maximum accepted key length.</summary>
    public int MaxKeyLength { get; set; } = 255;

    /// <summary>
    /// Gets or sets the maximum response body size that is cached. Larger responses are passed through
    /// and the key is released so that the client may retry.
    /// </summary>
    public int MaxResponseBodyBytes { get; set; } = 1024 * 1024;

    /// <summary>Gets or sets whether requests without a key are rejected with 400 on idempotent endpoints.</summary>
    public bool RequireKey { get; set; }

    /// <summary>Gets or sets whether 5xx responses are cached. By default they release the key.</summary>
    public bool CacheServerErrors { get; set; }

    /// <summary>
    /// Gets the response status codes that are never cached. A response with one of these codes releases the key so
    /// that the client's retry executes the handler again. Defaults to 408, 425 and 429, which tell the client to retry.
    /// </summary>
    public ISet<int> NonCacheableStatusCodes { get; } = new HashSet<int> { 408, 425, 429 };

    /// <summary>
    /// Gets or sets how the request body is fingerprinted. The default <see cref="FingerprintMode.Raw"/> treats any
    /// byte difference as a different request. Changing this value makes retries of keys recorded under the previous
    /// mode fail with 422, so change it only when no in-flight keys are expected to be retried.
    /// </summary>
    public FingerprintMode FingerprintMode { get; set; } = FingerprintMode.Raw;

    /// <summary>
    /// Gets the request headers whose names and values are included in the fingerprint, e.g. <c>Content-Type</c>.
    /// Matching is case-insensitive. Empty by default. Adding or removing a header changes fingerprints the same way
    /// as <see cref="FingerprintMode"/>.
    /// </summary>
    public ISet<string> FingerprintHeaders { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the HTTP methods the middleware applies to.</summary>
    public ISet<string> Methods { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "POST", "PATCH" };

    /// <summary>Gets the response headers that are stored and replayed. Matching is case-insensitive.</summary>
    public ISet<string> ReplayHeaders { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type",
        "Content-Language",
        "Location",
        "ETag",
        "Last-Modified",
        "Cache-Control",
    };

    /// <summary>Gets or sets how often the background cleanup removes expired records. Zero disables it.</summary>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromMinutes(5);

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(HeaderName))
        {
            throw new InvalidOperationException("IdempotencyOptions.HeaderName must be set.");
        }

        if (Ttl <= TimeSpan.Zero || InFlightTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("IdempotencyOptions.Ttl and InFlightTimeout must be positive.");
        }

        if (MaxKeyLength <= 0 || MaxResponseBodyBytes < 0)
        {
            throw new InvalidOperationException("IdempotencyOptions limits must not be negative.");
        }

        if (CleanupInterval < TimeSpan.Zero)
        {
            throw new InvalidOperationException("IdempotencyOptions.CleanupInterval must not be negative.");
        }

        if (!Enum.IsDefined(FingerprintMode))
        {
            throw new InvalidOperationException("IdempotencyOptions.FingerprintMode is not a valid value.");
        }

        if (FingerprintHeaders.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException("IdempotencyOptions.FingerprintHeaders must not contain empty names.");
        }
    }
}
