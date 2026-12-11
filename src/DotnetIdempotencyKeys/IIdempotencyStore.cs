namespace DotnetIdempotencyKeys;

/// <summary>Outcome of <see cref="IIdempotencyStore.TryBeginAsync"/>.</summary>
public enum BeginOutcome
{
    /// <summary>The key was free; the caller now owns the in-flight lock and must complete or release it.</summary>
    Started = 0,

    /// <summary>Another request with the same key and fingerprint is still executing.</summary>
    InProgress = 1,

    /// <summary>The key was already completed with the same fingerprint; replay the cached response.</summary>
    Completed = 2,

    /// <summary>The key exists with a different request fingerprint.</summary>
    FingerprintMismatch = 3,
}

/// <summary>Result of an attempt to claim an idempotency key.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Existing">The existing record when the outcome is not <see cref="BeginOutcome.Started"/>.</param>
/// <param name="LockToken">Owner token of the new in-flight lock, set when the outcome is <see cref="BeginOutcome.Started"/>. Pass it to the token overloads of <see cref="IIdempotencyStore.CompleteAsync(string, CachedResponse, DateTimeOffset, string?, CancellationToken)"/> and <see cref="IIdempotencyStore.ReleaseAsync(string, string?, CancellationToken)"/>; <c>null</c> for stores that do not issue tokens.</param>
public readonly record struct BeginResult(BeginOutcome Outcome, IdempotencyRecord? Existing, string? LockToken = null);

/// <summary>Persists idempotency keys. Implementations must make <see cref="TryBeginAsync"/> atomic.</summary>
public interface IIdempotencyStore
{
    /// <summary>
    /// Atomically claims <paramref name="key"/> for a new request, or reports the state of an existing,
    /// non-expired record.
    /// </summary>
    /// <param name="key">The idempotency key.</param>
    /// <param name="fingerprint">The request fingerprint.</param>
    /// <param name="now">The current time.</param>
    /// <param name="lockTimeout">How long the in-flight lock is valid.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<BeginResult> TryBeginAsync(string key, string fingerprint, DateTimeOffset now, TimeSpan lockTimeout, CancellationToken cancellationToken = default);

    /// <summary>Marks an in-flight key as completed and stores its response.</summary>
    /// <param name="key">The idempotency key.</param>
    /// <param name="response">The response to cache.</param>
    /// <param name="expiresAt">When the cached response expires.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task CompleteAsync(string key, CachedResponse response, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);

    /// <summary>Removes an in-flight key so the request may be retried. Completed keys are left untouched.</summary>
    /// <param name="key">The idempotency key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task ReleaseAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks an in-flight key as completed, but only if <paramref name="lockToken"/> still owns its lock. A stale token
    /// (the lock expired and was taken over) is ignored and leaves the current record unchanged.
    /// </summary>
    /// <param name="key">The idempotency key.</param>
    /// <param name="response">The response to cache.</param>
    /// <param name="expiresAt">When the cached response expires.</param>
    /// <param name="lockToken">The token from <see cref="BeginResult.LockToken"/>, or <c>null</c> to skip the ownership check.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task CompleteAsync(string key, CachedResponse response, DateTimeOffset expiresAt, string? lockToken, CancellationToken cancellationToken = default)
        => CompleteAsync(key, response, expiresAt, cancellationToken);

    /// <summary>
    /// Removes an in-flight key, but only if <paramref name="lockToken"/> still owns its lock. A stale token is ignored, so a
    /// request whose lock expired cannot delete the lock of the request that took it over.
    /// </summary>
    /// <param name="key">The idempotency key.</param>
    /// <param name="lockToken">The token from <see cref="BeginResult.LockToken"/>, or <c>null</c> to skip the ownership check.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task ReleaseAsync(string key, string? lockToken, CancellationToken cancellationToken = default)
        => ReleaseAsync(key, cancellationToken);

    /// <summary>Gets a record regardless of expiry, or <c>null</c>.</summary>
    /// <param name="key">The idempotency key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<IdempotencyRecord?> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Deletes all records expired at <paramref name="now"/> and returns how many were removed.</summary>
    /// <param name="now">The current time.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<int> RemoveExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken = default);
}
