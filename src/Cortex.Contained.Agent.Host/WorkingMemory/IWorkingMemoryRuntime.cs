namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>What the agent runtime uses of working memory (implemented by <see cref="WorkingMemoryService"/>).</summary>
public interface IWorkingMemoryRuntime
{
    /// <summary>The effective options now (configuration overlaid with the owner's experiment switches).</summary>
    WorkingMemoryOptions Options { get; }

    /// <summary>True when <paramref name="channelId"/> is one of the owner's private channels.</summary>
    bool IsPrivateChannel(string? channelId);

    /// <summary>Enqueues an update for a completed private turn (no-op when Part A is off or the channel is not private). Never blocks.</summary>
    void OnTurnCompleted(WorkingMemoryTrigger trigger);

    /// <summary>True while a queued or running update has not finished (the verbatim window must still cover it).</summary>
    bool HasPendingUpdates { get; }

    /// <summary>Clears all versions (<paramref name="reason"/>: <c>owner</c>, <c>reset</c>, <c>reset_all</c>); returns how many were deleted.</summary>
    Task<int> ClearAsync(string reason, CancellationToken cancellationToken);

    /// <summary>Waits until no update is queued or running; false when <paramref name="timeout"/> passes first (Part B uses it).</summary>
    Task<bool> WaitForIdleAsync(TimeSpan timeout, CancellationToken cancellationToken);
}
