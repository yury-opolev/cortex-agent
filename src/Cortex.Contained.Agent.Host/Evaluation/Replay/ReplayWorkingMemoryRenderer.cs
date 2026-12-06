using Cortex.Contained.Agent.Host.WorkingMemory;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>
/// The per-turn working-memory block, rendered by the shipped <see cref="WorkingMemoryRenderer"/>, so the models see
/// exactly the block that ships — for the real reflector and the prototype alike, so an A/B of the two changes only the
/// reflector. Threads past the TTL or without an owner message behind them are not rendered and at most
/// <c>MaxThreads</c> are; thread text is flattened so it cannot close or reopen the element.
/// </summary>
public static class ReplayWorkingMemoryRenderer
{
    public static string? Render(ReplayWorkingMemoryState state, DateTimeOffset now, TimeZoneInfo zone, ReplayWorkingMemoryProfile profile)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(zone);
        ArgumentNullException.ThrowIfNull(profile);
        return state.UpdatedAt is { } updated
            ? WorkingMemoryRenderer.RenderBlock(ReplayWorkingMemoryReflectorAdapter.ToThreads(state.Threads), updated, now, zone, profile.MaxThreads, profile.ThreadTtlHours)
            : null;
    }
}
