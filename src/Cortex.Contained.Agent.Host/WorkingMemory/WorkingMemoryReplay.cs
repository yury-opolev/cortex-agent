namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>One past turn for a replay: when it completed and the exchanges it produced.</summary>
/// <param name="CompletedAt">Completion time (the reflector's <c>now</c>).</param>
/// <param name="Exchanges">Its exchanges, oldest first.</param>
public sealed record WorkingMemoryReplayTurn(DateTimeOffset CompletedAt, IReadOnlyList<WorkingMemoryExchange> Exchanges);

/// <summary>What one replay step did.</summary>
/// <param name="At">The turn's completion time.</param>
/// <param name="Outcome">Reflector outcome.</param>
/// <param name="Threads">Threads after the step.</param>
/// <param name="Applied">Ops applied.</param>
/// <param name="DroppedOps">Ops dropped (all reasons).</param>
/// <param name="Expired">Threads faded out.</param>
public sealed record WorkingMemoryReplayStep(DateTimeOffset At, WorkingMemoryOutcome Outcome, int Threads, int Applied, int DroppedOps, int Expired);

/// <summary>The working memory after a replay, and its steps.</summary>
/// <param name="Threads">Final threads.</param>
/// <param name="Steps">One step per turn, in time order.</param>
public sealed record WorkingMemoryReplayResult(IReadOnlyList<WorkingMemoryThread> Threads, IReadOnlyList<WorkingMemoryReplayStep> Steps);

/// <summary>Builds working memory from a sequence of past turns with any <see cref="IWorkingMemoryReflector"/> (offline evaluation).</summary>
public static class WorkingMemoryReplay
{
    /// <summary>Applies the turns in completion order; a non-updated step keeps the threads, like the live service.</summary>
    public static async Task<WorkingMemoryReplayResult> BuildAsync(
        IWorkingMemoryReflector reflector,
        IReadOnlyList<WorkingMemoryReplayTurn> turns,
        IReadOnlyList<WorkingMemoryThread>? initial,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reflector);
        ArgumentNullException.ThrowIfNull(turns);
        IReadOnlyList<WorkingMemoryThread> current = initial ?? [];
        var steps = new List<WorkingMemoryReplayStep>(turns.Count);
        foreach (var turn in turns.OrderBy(t => t.CompletedAt))
        {
            var reflection = await reflector.ApplyAsync(current, turn.Exchanges, turn.CompletedAt, cancellationToken).ConfigureAwait(false);
            if (reflection.Outcome == WorkingMemoryOutcome.Updated)
            {
                current = reflection.Threads;
            }

            steps.Add(new WorkingMemoryReplayStep(turn.CompletedAt, reflection.Outcome, current.Count, reflection.Applied, reflection.Dropped.Values.Sum(), reflection.Expired));
        }

        return new WorkingMemoryReplayResult(current, steps);
    }
}
