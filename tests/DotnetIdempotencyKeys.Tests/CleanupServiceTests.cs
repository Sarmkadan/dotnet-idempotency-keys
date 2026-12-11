using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace DotnetIdempotencyKeys.Tests;

public class CleanupServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task Loop_RemovesExpiredRecords_WhenIntervalElapses()
    {
        var clock = new TimerTrackingClock(Start);
        var inner = new InMemoryIdempotencyStore();
        var store = new RecordingStore(inner);
        await Seed(inner, "expired", Start.AddMinutes(1));
        await Seed(inner, "live", Start.AddHours(1));
        using var service = CreateService(store, clock, Interval);

        await service.StartAsync(CancellationToken.None);
        await clock.TimerCreated.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(Interval);
        await store.WaitForPassAsync();

        Assert.Null(await inner.GetAsync("expired"));
        Assert.NotNull(await inner.GetAsync("live"));
        Assert.Equal(1, inner.Count);
        await StopAsync(service);
    }

    [Fact]
    public async Task ZeroInterval_StartsNoLoop()
    {
        var clock = new TimerTrackingClock(Start);
        var inner = new InMemoryIdempotencyStore();
        var store = new RecordingStore(inner);
        await Seed(inner, "expired", Start.AddMinutes(1));
        using var service = CreateService(store, clock, TimeSpan.Zero);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromDays(1));

        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
        Assert.False(clock.TimerCreated.IsCompleted);
        Assert.Equal(0, store.Passes);
        Assert.Equal(1, inner.Count);
    }

    [Fact]
    public async Task LoopKeepsRunning_WhenAPassThrows()
    {
        var clock = new TimerTrackingClock(Start);
        var store = new RecordingStore(new InMemoryIdempotencyStore(), failingPasses: 1);
        using var service = CreateService(store, clock, Interval);

        await service.StartAsync(CancellationToken.None);
        await clock.TimerCreated.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(Interval);
        await store.WaitForPassAsync();
        Assert.Equal(1, store.Passes);

        clock.Advance(Interval);
        await store.WaitForPassAsync();

        Assert.Equal(2, store.Passes);
        Assert.False(service.ExecuteTask!.IsCompleted);
        await StopAsync(service);
    }

    [Fact]
    public async Task StopAsync_CompletesPromptly_WhileWaitingForNextTick()
    {
        var clock = new TimerTrackingClock(Start);
        var store = new RecordingStore(new InMemoryIdempotencyStore());
        using var service = CreateService(store, clock, Interval);

        await service.StartAsync(CancellationToken.None);
        await clock.TimerCreated.WaitAsync(TimeSpan.FromSeconds(5));
        await StopAsync(service);

        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Equal(0, store.Passes);
    }

    private static IdempotencyCleanupService CreateService(IIdempotencyStore store, TimeProvider time, TimeSpan interval) =>
        new(store, Options.Create(new IdempotencyOptions { CleanupInterval = interval }), time, NullLogger<IdempotencyCleanupService>.Instance);

    private static async Task Seed(InMemoryIdempotencyStore store, string key, DateTimeOffset expiresAt)
    {
        await store.TryBeginAsync(key, "fingerprint", Start, TimeSpan.FromSeconds(30));
        await store.CompleteAsync(key, new CachedResponse(201, new Dictionary<string, string[]>(), Array.Empty<byte>()), expiresAt);
    }

    private static async Task StopAsync(IdempotencyCleanupService service)
    {
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1));
    }

    /// <summary>A fake clock that signals when a timer is created, so tests can advance only after the service is waiting for a tick.</summary>
    private sealed class TimerTrackingClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private readonly TaskCompletionSource _timerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task TimerCreated => _timerCreated.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _timerCreated.TrySetResult();
            return timer;
        }
    }

    /// <summary>Forwards to an in-memory store and signals each cleanup pass; the first <c>failingPasses</c> passes throw.</summary>
    private sealed class RecordingStore(InMemoryIdempotencyStore inner, int failingPasses = 0) : IIdempotencyStore
    {
        private readonly Channel<int> _completedPasses = Channel.CreateUnbounded<int>();
        private int _passes;

        public int Passes => Volatile.Read(ref _passes);

        public async Task WaitForPassAsync()
        {
            await _completedPasses.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }

        public Task<BeginResult> TryBeginAsync(string key, string fingerprint, DateTimeOffset now, TimeSpan lockTimeout, CancellationToken cancellationToken = default)
            => inner.TryBeginAsync(key, fingerprint, now, lockTimeout, cancellationToken);

        public Task CompleteAsync(string key, CachedResponse response, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
            => inner.CompleteAsync(key, response, expiresAt, cancellationToken);

        public Task CompleteAsync(string key, CachedResponse response, DateTimeOffset expiresAt, string? lockToken, CancellationToken cancellationToken = default)
            => inner.CompleteAsync(key, response, expiresAt, lockToken, cancellationToken);

        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
            => inner.ReleaseAsync(key, cancellationToken);

        public Task ReleaseAsync(string key, string? lockToken, CancellationToken cancellationToken = default)
            => inner.ReleaseAsync(key, lockToken, cancellationToken);

        public Task<IdempotencyRecord?> GetAsync(string key, CancellationToken cancellationToken = default)
            => inner.GetAsync(key, cancellationToken);

        public async Task<int> RemoveExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var pass = Interlocked.Increment(ref _passes);
            try
            {
                if (pass <= failingPasses)
                {
                    throw new InvalidOperationException("Simulated store failure.");
                }

                return await inner.RemoveExpiredAsync(now, cancellationToken);
            }
            finally
            {
                _completedPasses.Writer.TryWrite(pass);
            }
        }
    }
}
