using System.Collections.Concurrent;

namespace DotnetIdempotencyKeys.TestApp;

/// <summary>Counts handler executions so tests can detect duplicate side effects.</summary>
public sealed class SideEffects
{
    private readonly ConcurrentDictionary<string, int> _counters = new();

    /// <summary>Gets the gate the slow endpoint awaits.</summary>
    public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Hold points consumed in arrival order by the held endpoint; requests without one return immediately.</summary>
    public ConcurrentQueue<Hold> Holds { get; } = new();

    /// <summary>Increments and returns a named counter.</summary>
    public int Increment(string name) => _counters.AddOrUpdate(name, 1, (_, v) => v + 1);

    /// <summary>Reads a named counter.</summary>
    public int Get(string name) => _counters.TryGetValue(name, out var v) ? v : 0;
}

/// <summary>Pauses one call to the held endpoint so a test can interleave another request.</summary>
public sealed class Hold
{
    /// <summary>Completes when the handler reaches the hold point.</summary>
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completing this lets the paused handler finish.</summary>
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
