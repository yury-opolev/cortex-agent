namespace Cortex.Contained.Agent.Host.Memory;

/// <summary>Status values of <c>maintenance_runs</c> and <c>maintenance_steps</c> (content-free).</summary>
public static class MaintenanceStatuses
{
    /// <summary>In progress (or interrupted by a crash).</summary>
    public const string Running = "running";

    /// <summary>A run finished every step.</summary>
    public const string Completed = "completed";

    /// <summary>A legacy run failed.</summary>
    public const string Failed = "failed";

    /// <summary>A run finished but at least one step failed or ran out of budget.</summary>
    public const string Partial = "partial";

    /// <summary>A step finished.</summary>
    public const string Done = "done";

    /// <summary>Waiting for the owner to be idle, or stopped at the window end; resumes at its cursor.</summary>
    public const string Paused = "paused";

    /// <summary>The owner stayed busy until the window ended; the next night resumes at the cursor.</summary>
    public const string SkippedBusy = "skipped_busy";

    /// <summary>The step's LLM budget ran out; the next night resumes at the cursor.</summary>
    public const string BudgetExhausted = "budget_exhausted";
}

/// <summary>One <c>maintenance_runs</c> row.</summary>
public sealed record MaintenanceRunRecord(long Id, string TaskName, DateOnly TargetDate, string Status, DateTimeOffset StartedAtUtc, DateTimeOffset? FinishedAtUtc);

/// <summary>One <c>maintenance_steps</c> row (cursor and counts are content-free).</summary>
public sealed record MaintenanceStepRecord(long RunId, string Step, string Status, string? Cursor, int LlmCalls, string? CountsJson, DateTimeOffset UpdatedAtUtc);
