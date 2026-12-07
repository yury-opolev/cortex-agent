namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>Result class of one reflector call.</summary>
public enum WorkingMemoryOutcome
{
    /// <summary>The ops were applied; <see cref="WorkingMemoryReflection.Threads"/> is the new working memory.</summary>
    Updated,

    /// <summary>Nothing new to reflect on; the model was not called.</summary>
    NoExchanges,

    /// <summary>Provider error, empty answer or timeout.</summary>
    Failed,

    /// <summary>The answer was not the op contract.</summary>
    InvalidOutput,

    /// <summary>The answer was longer than <see cref="WorkingMemoryOptions.RunawayChars"/> or was cut by the token limit.</summary>
    Runaway,
}

/// <summary>The result of <see cref="IWorkingMemoryReflector.ApplyAsync"/>.</summary>
/// <param name="Outcome">Result class.</param>
/// <param name="Threads">New threads when <see cref="WorkingMemoryOutcome.Updated"/>; otherwise the previous threads, unchanged.</param>
/// <param name="Applied">Ops applied.</param>
/// <param name="Dropped">Ops dropped by <see cref="WorkingMemoryDropReasons"/>.</param>
/// <param name="Expired">Threads removed because they were past the TTL.</param>
/// <param name="FailureReason">Error class for <see cref="WorkingMemoryOutcome.Failed"/>/<see cref="WorkingMemoryOutcome.InvalidOutput"/>/<see cref="WorkingMemoryOutcome.Runaway"/> (never content).</param>
public sealed record WorkingMemoryReflection(
    WorkingMemoryOutcome Outcome,
    IReadOnlyList<WorkingMemoryThread> Threads,
    int Applied,
    IReadOnlyDictionary<string, int> Dropped,
    int Expired,
    string? FailureReason)
{
    /// <summary>For a <see cref="WorkingMemoryOutcome.Failed"/> provider call: the provider's label (<c>HTTP 400</c>, <c>transport error</c>), never its text; null otherwise.</summary>
    public string? FailureStatus { get; init; }
}

/// <summary>
/// One working-memory update: previous threads + the new exchanges (time order) at owner time <c>now</c> → the new
/// threads, through one LLM call that returns per-thread edit ops. No queue, store or runtime is involved, so the
/// offline replay evaluation calls the real implementation (<see cref="WorkingMemoryReflector"/>) directly.
/// </summary>
public interface IWorkingMemoryReflector
{
    /// <summary>Applies the exchanges to <paramref name="previous"/>. Never throws for provider or output failures.</summary>
    Task<WorkingMemoryReflection> ApplyAsync(
        IReadOnlyList<WorkingMemoryThread> previous,
        IReadOnlyList<WorkingMemoryExchange> exchanges,
        DateTimeOffset now,
        CancellationToken cancellationToken);
}
