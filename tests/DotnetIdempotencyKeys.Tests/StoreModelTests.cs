using System.Globalization;

namespace DotnetIdempotencyKeys.Tests;

/// <summary>
/// Seeded, model-based tests: long random operation sequences run against both real stores and a plain reference model,
/// requiring step-by-step agreement. Failures name the seed and step so they can be replayed.
/// </summary>
public sealed class StoreModelTests
{
    private const int StepsPerSequence = 2_000;
    private const int HistoryLength = 10;
    private const int MaxClockStepMs = 90_000;

    private static readonly string[] Keys = ["k0", "k1", "k2", "k3", "k4", "k5"];
    private static readonly string[] Fingerprints = ["fa", "fb"];
    private static readonly TimeSpan[] LockTimeouts = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];
    private static readonly TimeSpan[] Ttls = [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5)];
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(42)]
    [InlineData(2026)]
    public async Task RandomSequences_AllStoresAgreeWithModel(int seed)
    {
        var rng = new Random(seed);
        var model = new ModelStore();
        var inMemory = new InMemoryIdempotencyStore();
        using var sqlite = new SqliteIdempotencyStore("Data Source=:memory:");
        var stores = new (string Name, IIdempotencyStore Store)[] { ("InMemory", inMemory), ("Sqlite", sqlite) };
        var now = Start;
        var history = new Queue<string>();

        for (var step = 0; step < StepsPerSequence; step++)
        {
            now = now.AddMilliseconds(rng.Next(0, MaxClockStepMs + 1));
            var op = NextOp(rng, step, now);

            history.Enqueue(op.Describe());
            if (history.Count > HistoryLength)
            {
                history.Dequeue();
            }

            var expectedOutcome = ApplyToModel(model, op);
            foreach (var (name, store) in stores)
            {
                var actualOutcome = await ApplyAsync(store, op);
                if (actualOutcome != expectedOutcome)
                {
                    Fail(seed, step, name, $"outcome: model={expectedOutcome} store={actualOutcome}", history);
                }
            }

            // Only RemoveExpired can change keys other than the one the operation names.
            var keysToCheck = op.Kind == OpKind.RemoveExpired ? Keys : new[] { op.Key };
            foreach (var key in keysToCheck)
            {
                var expected = model.Get(key);
                foreach (var (name, store) in stores)
                {
                    var actual = Project(await store.GetAsync(key));
                    if (!SameProjection(expected, actual))
                    {
                        Fail(seed, step, name, $"record '{key}': model={Describe(expected)} store={Describe(actual)}", history);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Documents today's behaviour: <see cref="IIdempotencyStore.CompleteAsync(string, CachedResponse, DateTimeOffset, CancellationToken)"/>
    /// does not check <c>ExpiresAt</c>. An owner whose in-flight lock lapsed can still complete the record, as long as no
    /// one else has claimed it. Both stores must match. This is pinned, not endorsed: fixing it is a separate decision.
    /// </summary>
    [Theory]
    [InlineData("InMemory")]
    [InlineData("Sqlite")]
    public async Task Sequence_CompleteAfterLockExpiry_StillCompletes(string kind)
    {
        var store = NewStore(kind);
        using var disposable = store as IDisposable;
        var t0 = Start;

        var first =await store.TryBeginAsync("k", "fa", t0, TimeSpan.FromSeconds(30));
        Assert.Equal(BeginOutcome.Started, first.Outcome);

        // The 30 s lock has lapsed, but nobody has reclaimed the key.
        var late = t0.AddSeconds(60);
        await store.CompleteAsync("k", Response(201, 7), late.AddMinutes(5));

        var record = await store.GetAsync("k");
        Assert.Equal(IdempotencyStatus.Completed, record!.Status);
        Assert.Equal(201, record.Response!.StatusCode);
        Assert.Equal(new byte[] { 7 }, record.Response.Body);

        var replay = await store.TryBeginAsync("k", "fa", late.AddSeconds(1), TimeSpan.FromSeconds(30));
        Assert.Equal(BeginOutcome.Completed, replay.Outcome);
    }

    /// <summary>
    /// Documents today's behaviour: when the first owner's lock expires and a second owner reclaims the key, the first
    /// owner's late <c>CompleteAsync</c> (no token) is applied to the second owner's in-flight record. The second owner's
    /// own completion then finds the record no longer in flight and is ignored. Pinned here, not fixed.
    /// </summary>
    [Theory]
    [InlineData("InMemory")]
    [InlineData("Sqlite")]
    public async Task Sequence_ReclaimThenLateCompleteFromFirstOwner_OverwritesSecondOwner(string kind)
    {
        var store = NewStore(kind);
        using var disposable = store as IDisposable;
        var t0 = Start;

        var firstOwner = await store.TryBeginAsync("k", "fa", t0, TimeSpan.FromSeconds(30));
        Assert.Equal(BeginOutcome.Started, firstOwner.Outcome);

        var reclaimAt = t0.AddSeconds(60);
        var secondOwner = await store.TryBeginAsync("k", "fa", reclaimAt, TimeSpan.FromSeconds(30));
        Assert.Equal(BeginOutcome.Started, secondOwner.Outcome);

        // The first owner finishes late and completes the key that now belongs to the second owner.
        await store.CompleteAsync("k", Response(201, 1), reclaimAt.AddMinutes(5));
        var record = await store.GetAsync("k");
        Assert.Equal(IdempotencyStatus.Completed, record!.Status);
        Assert.Equal(201, record.Response!.StatusCode);
        Assert.Equal(new byte[] { 1 }, record.Response.Body);

        // The second owner's completion is ignored because the record is no longer in flight.
        await store.CompleteAsync("k", Response(202, 2), reclaimAt.AddMinutes(5));
        var after = await store.GetAsync("k");
        Assert.Equal(201, after!.Response!.StatusCode);

        var replay = await store.TryBeginAsync("k", "fa", reclaimAt.AddSeconds(1), TimeSpan.FromSeconds(30));
        Assert.Equal(BeginOutcome.Completed, replay.Outcome);
        Assert.Equal(201, replay.Existing!.Response!.StatusCode);
    }

    private static IIdempotencyStore NewStore(string kind) =>
        kind == "Sqlite" ? new SqliteIdempotencyStore("Data Source=:memory:") : new InMemoryIdempotencyStore();

    private static CachedResponse Response(int statusCode, byte bodyByte) => new(
        statusCode,
        new Dictionary<string, string[]> { ["X-Owner"] = [bodyByte.ToString(CultureInfo.InvariantCulture)] },
        [bodyByte]);

    private enum OpKind
    {
        TryBegin,
        Complete,
        Release,
        Get,
        RemoveExpired,
    }

    private sealed record Op(
        int Step,
        OpKind Kind,
        DateTimeOffset Now,
        string Key,
        string Fingerprint,
        TimeSpan LockTimeout,
        TimeSpan Ttl,
        CachedResponse? Response)
    {
        public string Describe() => Kind switch
        {
            OpKind.TryBegin => $"#{Step} {Now:O} TryBegin {Key} fp={Fingerprint} lock={LockTimeout.TotalSeconds}s",
            OpKind.Complete => $"#{Step} {Now:O} Complete {Key} status={Response!.StatusCode} bodyLen={Response.Body.Length} ttl={Ttl.TotalSeconds}s",
            OpKind.Release => $"#{Step} {Now:O} Release {Key}",
            OpKind.Get => $"#{Step} {Now:O} Get {Key}",
            _ => $"#{Step} {Now:O} RemoveExpired",
        };
    }

    private static Op NextOp(Random rng, int step, DateTimeOffset now)
    {
        var roll = rng.Next(100);
        var kind = roll switch
        {
            < 40 => OpKind.TryBegin,
            < 65 => OpKind.Complete,
            < 75 => OpKind.Release,
            < 90 => OpKind.Get,
            _ => OpKind.RemoveExpired,
        };

        var key = Keys[rng.Next(Keys.Length)];
        var fingerprint = Fingerprints[rng.Next(Fingerprints.Length)];
        var lockTimeout = LockTimeouts[rng.Next(LockTimeouts.Length)];
        var ttl = Ttls[rng.Next(Ttls.Length)];

        CachedResponse? response = null;
        if (kind == OpKind.Complete)
        {
            var body = new byte[rng.Next(0, 17)];
            rng.NextBytes(body);
            response = new CachedResponse(
                200 + step % 300,
                new Dictionary<string, string[]> { ["X-Step"] = [step.ToString(CultureInfo.InvariantCulture)] },
                body);
        }

        return new Op(step, kind, now, key, fingerprint, lockTimeout, ttl, response);
    }

    /// <summary>Applies an operation to the store and returns its observable result, or an empty string when there is none.</summary>
    private static async Task<string> ApplyAsync(IIdempotencyStore store, Op op)
    {
        switch (op.Kind)
        {
            case OpKind.TryBegin:
                return (await store.TryBeginAsync(op.Key, op.Fingerprint, op.Now, op.LockTimeout)).Outcome.ToString();
            case OpKind.Complete:
                await store.CompleteAsync(op.Key, op.Response!, op.Now + op.Ttl);
                return string.Empty;
            case OpKind.Release:
                await store.ReleaseAsync(op.Key);
                return string.Empty;
            case OpKind.Get:
                return string.Empty;
            default:
                return (await store.RemoveExpiredAsync(op.Now)).ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Applies an operation to the model and returns the same observable result as <see cref="ApplyAsync"/>.</summary>
    private static string ApplyToModel(ModelStore model, Op op)
    {
        switch (op.Kind)
        {
            case OpKind.TryBegin:
                return model.TryBegin(op.Key, op.Fingerprint, op.Now, op.LockTimeout);
            case OpKind.Complete:
                model.Complete(op.Key, op.Response!, op.Now + op.Ttl);
                return string.Empty;
            case OpKind.Release:
                model.Release(op.Key);
                return string.Empty;
            case OpKind.Get:
                return string.Empty;
            default:
                return model.RemoveExpired(op.Now).ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>The observable state of a record, as compared between the model and the stores.</summary>
    private sealed record Projection(
        string Fingerprint,
        IdempotencyStatus Status,
        DateTimeOffset CreatedAt,
        DateTimeOffset ExpiresAt,
        int? StatusCode,
        byte[]? Body);

    private static Projection? Project(IdempotencyRecord? record) => record is null
        ? null
        : new Projection(record.Fingerprint, record.Status, record.CreatedAt, record.ExpiresAt, record.Response?.StatusCode, record.Response?.Body);

    private static bool SameProjection(Projection? expected, Projection? actual)
    {
        if (expected is null || actual is null)
        {
            return expected is null && actual is null;
        }

        var sameBody = expected.Body is null || actual.Body is null
            ? expected.Body is null && actual.Body is null
            : expected.Body.AsSpan().SequenceEqual(actual.Body);

        return expected.Fingerprint == actual.Fingerprint
            && expected.Status == actual.Status
            && expected.CreatedAt == actual.CreatedAt
            && expected.ExpiresAt == actual.ExpiresAt
            && expected.StatusCode == actual.StatusCode
            && sameBody;
    }

    private static string Describe(Projection? projection) => projection is null
        ? "null"
        : $"{{fp={projection.Fingerprint} status={projection.Status} created={projection.CreatedAt:O} expires={projection.ExpiresAt:O} code={projection.StatusCode?.ToString(CultureInfo.InvariantCulture) ?? "null"} bodyLen={projection.Body?.Length.ToString(CultureInfo.InvariantCulture) ?? "null"}}}";

    private static void Fail(int seed, int step, string store, string detail, IEnumerable<string> history) =>
        Assert.Fail($"seed={seed} step={step} store={store}: {detail}\nlast operations:\n  {string.Join("\n  ", history)}");

    /// <summary>The reference model: the documented contract in the most literal form.</summary>
    private sealed class ModelStore
    {
        private readonly Dictionary<string, (string Fingerprint, IdempotencyStatus Status, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, int? StatusCode, byte[]? Body)> _records =
            new(StringComparer.Ordinal);

        public string TryBegin(string key, string fingerprint, DateTimeOffset now, TimeSpan lockTimeout)
        {
            if (_records.TryGetValue(key, out var existing) && existing.ExpiresAt > now)
            {
                if (existing.Fingerprint != fingerprint)
                {
                    return BeginOutcome.FingerprintMismatch.ToString();
                }

                return (existing.Status == IdempotencyStatus.Completed ? BeginOutcome.Completed : BeginOutcome.InProgress).ToString();
            }

            _records[key] = (fingerprint, IdempotencyStatus.InProgress, now, now + lockTimeout, null, null);
            return BeginOutcome.Started.ToString();
        }

        public void Complete(string key, CachedResponse response, DateTimeOffset expiresAt)
        {
            if (_records.TryGetValue(key, out var existing) && existing.Status == IdempotencyStatus.InProgress)
            {
                _records[key] = (existing.Fingerprint, IdempotencyStatus.Completed, existing.CreatedAt, expiresAt, response.StatusCode, response.Body.ToArray());
            }
        }

        public void Release(string key)
        {
            if (_records.TryGetValue(key, out var existing) && existing.Status == IdempotencyStatus.InProgress)
            {
                _records.Remove(key);
            }
        }

        public Projection? Get(string key)
        {
            if (!_records.TryGetValue(key, out var record))
            {
                return null;
            }

            return new Projection(record.Fingerprint, record.Status, record.CreatedAt, record.ExpiresAt, record.StatusCode, record.Body);
        }

        public int RemoveExpired(DateTimeOffset now)
        {
            var expired = _records.Where(p => p.Value.ExpiresAt <= now).Select(p => p.Key).ToList();
            foreach (var key in expired)
            {
                _records.Remove(key);
            }

            return expired.Count;
        }
    }
}
