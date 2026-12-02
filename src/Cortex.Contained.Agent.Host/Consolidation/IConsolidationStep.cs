using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>How a step attempt ended (an exception is recorded as <c>failed</c> by the runner).</summary>
public enum StepStatus
{
    /// <summary>Finished; the next run starts the step afresh.</summary>
    Done,

    /// <summary>Stopped because the owner became busy or a message arrived; resume at the cursor.</summary>
    Paused,

    /// <summary>The LLM budget ran out; resume at the cursor (the next night).</summary>
    BudgetExhausted,
}

/// <summary>Everything a step needs for one attempt.</summary>
/// <param name="RunId">The maintenance run id (events use <c>nightly:{RunId}</c>).</param>
/// <param name="TargetDate">The owner-local day the run reviews.</param>
/// <param name="Cursor">Where to resume (content-free), or null to start.</param>
/// <param name="Budget">The night's LLM budget.</param>
/// <param name="Activity">Busy check and interrupt token.</param>
/// <param name="Clock">Owner zone and time.</param>
/// <param name="Window">The window the run belongs to.</param>
public sealed record StepContext(long RunId, DateOnly TargetDate, string? Cursor, ILlmBudget Budget, IAgentActivity Activity, OwnerClock Clock, NightWindow Window);

/// <summary>The outcome of one step attempt.</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Cursor">Where to resume (content-free); null when done.</param>
/// <param name="Counts">Counts for the run event and logs.</param>
public sealed record StepResult(StepStatus Status, string? Cursor, IReadOnlyDictionary<string, int> Counts)
{
    /// <summary>Finished.</summary>
    public static StepResult Done(IReadOnlyDictionary<string, int> counts) => new(StepStatus.Done, null, counts);

    /// <summary>Paused at <paramref name="cursor"/>.</summary>
    public static StepResult Paused(string? cursor, IReadOnlyDictionary<string, int> counts) => new(StepStatus.Paused, cursor, counts);

    /// <summary>Out of budget at <paramref name="cursor"/>.</summary>
    public static StepResult Exhausted(string? cursor, IReadOnlyDictionary<string, int> counts) => new(StepStatus.BudgetExhausted, cursor, counts);

    /// <summary>Stopped with <paramref name="status"/> at <paramref name="cursor"/>.</summary>
    public static StepResult Stopped(StepStatus status, string? cursor, IReadOnlyDictionary<string, int> counts) => new(status, cursor, counts);
}

/// <summary>
/// A step with its own last-completed-day state (<see cref="MaintenanceStore"/>). When the runner skips it (paused by
/// configuration) it advances that day, so re-enabling it does not replay long-past days.
/// </summary>
public interface ISkippableStep
{
    /// <summary>Sets the last-completed day to <paramref name="day"/> (never backwards).</summary>
    void MarkSkippedThrough(DateOnly day);
}

/// <summary>One nightly consolidation step. Steps check <see cref="StepContext.Activity"/> at safe points and pause.</summary>
public interface IConsolidationStep
{
    /// <summary>A <see cref="ConsolidationSteps"/> name.</summary>
    string Name { get; }

    /// <summary>Runs (or resumes) the step.</summary>
    Task<StepResult> RunAsync(StepContext context, CancellationToken cancellationToken);
}
