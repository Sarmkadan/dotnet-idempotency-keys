namespace DotnetIdempotencyKeys;

/// <summary>Process-local <see cref="IIdempotencyStore"/>. Suitable for single-instance deployments and tests.</summary>
public sealed class InMemoryIdempotencyStore : IIdempotencyStore
{
    private readonly Dictionary<string, IdempotencyRecord> _records = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>Gets the number of stored records, including expired ones not yet cleaned up.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _records.Count;
            }
        }
    }

    /// <inheritdoc />
    public Task<BeginResult> TryBeginAsync(string key, string fingerprint, DateTimeOffset now, TimeSpan lockTimeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(fingerprint);
        lock (_gate)
        {
            if (_records.TryGetValue(key, out var existing) && !existing.IsExpired(now))
            {
                return Task.FromResult(StoreLogic.Classify(existing, fingerprint));
            }

            _records[key] = new IdempotencyRecord(key, fingerprint, IdempotencyStatus.InProgress, now, now + lockTimeout, null);
            return Task.FromResult(new BeginResult(BeginOutcome.Started, null));
        }
    }

    /// <inheritdoc />
    public Task CompleteAsync(string key, CachedResponse response, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        lock (_gate)
        {
            if (_records.TryGetValue(key, out var existing) && existing.Status == IdempotencyStatus.InProgress)
            {
                var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
                foreach (var (name, values) in response.Headers)
                {
                    headers[name] = values;
                }

                var detached = response with { Headers = headers };
                _records[key] = existing with { Status = IdempotencyStatus.Completed, ExpiresAt = expiresAt, Response = detached };
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_records.TryGetValue(key, out var existing) && existing.Status == IdempotencyStatus.InProgress)
            {
                _records.Remove(key);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IdempotencyRecord?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_records.TryGetValue(key, out var record) ? record : null);
        }
    }

    /// <inheritdoc />
    public Task<int> RemoveExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var expired = _records.Where(p => p.Value.IsExpired(now)).Select(p => p.Key).ToList();
            foreach (var key in expired)
            {
                _records.Remove(key);
            }

            return Task.FromResult(expired.Count);
        }
    }
}

internal static class StoreLogic
{
    public static BeginResult Classify(IdempotencyRecord existing, string fingerprint)
    {
        if (!string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            return new BeginResult(BeginOutcome.FingerprintMismatch, existing);
        }

        return existing.Status == IdempotencyStatus.Completed
            ? new BeginResult(BeginOutcome.Completed, existing)
            : new BeginResult(BeginOutcome.InProgress, existing);
    }
}
