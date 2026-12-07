namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>One active thread of working memory (spec working-memory A1).</summary>
public sealed record ReplayWorkingMemoryThread(
    string Id,
    string Title,
    string State,
    IReadOnlyList<string> Channels,
    DateTimeOffset StartedAt,
    DateTimeOffset TouchedAt,
    IReadOnlyList<string> Refs)
{
    /// <summary>The owner's own messages that back the thread: like the shipped renderer, a thread with none is not rendered (versions cached before this existed have none).</summary>
    public IReadOnlyList<string> OwnerRefs { get; init; } = [];
}

/// <summary>A working-memory version as the harness stores it (JSON, sealed in the run store).</summary>
/// <param name="LastFailure">Why the last update kept the previous version (<c>llm_error</c>, <c>timeout</c>, <c>invalid_output</c>, <c>runaway</c>), or null.</param>
public sealed record ReplayWorkingMemoryState(int Version, DateTimeOffset? UpdatedAt, IReadOnlyList<ReplayWorkingMemoryThread> Threads, string? LastFailure = null)
{
    public static ReplayWorkingMemoryState Empty { get; } = new(0, null, []);

    /// <summary>For an <c>llm_error</c>: the provider's label (<c>HTTP 400</c>, …), never its text; a data-caused rejection is not retried.</summary>
    public string? FailureStatus { get; init; }
}

/// <summary>How much working memory a setting keeps: S1 7 concise threads, S2 12 richer threads.</summary>
public sealed record ReplayWorkingMemoryProfile(int MaxThreads, bool Rich, int ThreadTtlHours, int RunawayChars);

/// <summary>
/// The seam between the replay harness and working memory: one coalesced update of the previous version from the
/// exchanges (time-ordered, private channels only) that completed since it. The harness owns the lag rule, coalescing,
/// caching and rendering (<see cref="ReplayWorkingMemoryTimeline"/>, <see cref="ReplayWorkingMemoryRenderer"/>);
/// implementations own only the update — <see cref="ReplayWorkingMemoryReflectorAdapter"/> over the shipped
/// <c>IWorkingMemoryReflector</c> (default) or <see cref="PrototypeReplayWorkingMemory"/> (A/B).
/// Implementations never throw for provider failures: they return the previous version with <c>LastFailure</c>.
/// </summary>
public interface IReplayWorkingMemory
{
    Task<ReplayWorkingMemoryState> ApplyAsync(
        ReplayWorkingMemoryState previous,
        IReadOnlyList<ReplayExchange> exchanges,
        DateTimeOffset now,
        ReplayWorkingMemoryProfile profile,
        CancellationToken cancellationToken);
}
