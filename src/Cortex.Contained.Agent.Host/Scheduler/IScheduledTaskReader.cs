namespace Cortex.Contained.Agent.Host.Scheduler;

/// <summary>Read side of the scheduler used by the state snapshot.</summary>
public interface IScheduledTaskReader
{
    /// <summary>Pending or running tasks, by next execution.</summary>
    IReadOnlyList<ScheduledTask> GetActive();

    /// <summary>Tasks that last fired at or after <paramref name="since"/>, newest first.</summary>
    IReadOnlyList<ScheduledTask> GetRecentlyExecuted(DateTimeOffset since);
}
