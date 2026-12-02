using System.Text.Json;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>How a <see cref="ConsolidationRunner.RunAsync"/> call ended.</summary>
public enum ConsolidationRunOutcome
{
    /// <summary>Every step finished.</summary>
    Completed,

    /// <summary>Finished, but a step failed or ran out of budget.</summary>
    Partial,

    /// <summary>The target date was already completed (or partial); nothing ran.</summary>
    AlreadyCompleted,

    /// <summary>Another run is in progress; nothing ran.</summary>
    AlreadyRunning,

    /// <summary>The owner stayed busy until the window ended.</summary>
    SkippedBusy,

    /// <summary>The window ended between steps or while a step was paused.</summary>
    WindowEnded,
}

/// <summary>
/// Runs the consolidation steps of one night (spec §2): fixed order, checkpoint after every attempt in
/// <c>maintenance_steps</c>, busy = wait and re-check every 10 minutes until the window ends (never interrupt),
/// resume a crashed run at its cursors, carry unfinished steps' cursors to the next night, restore the run's budget
/// use, and record one content-free <c>consolidation_run</c> event when it stops.
/// </summary>
public sealed partial class ConsolidationRunner
{
    /// <summary>Maintenance task name of the nightly run.</summary>
    public const string TaskName = "nightly-consolidation";

    /// <summary>Counts recorded for a step skipped by <see cref="ConsolidationOptions.PausedSteps"/>.</summary>
    private const string PausedCounts = "{\"paused\":1}";

    /// <summary>Re-check interval while the owner is busy (and after a paused step).</summary>
    internal static readonly TimeSpan BusyRecheck = TimeSpan.FromMinutes(10);

    private readonly IReadOnlyList<IConsolidationStep> steps;
    private readonly MaintenanceStore store;
    private readonly IAgentActivity activity;
    private readonly OwnerClock clock;
    private readonly TimeProvider time;
    private readonly Func<ConsolidationOptions> options;
    private readonly ConsolidationEventRecorder events;
    private readonly ILogger<ConsolidationRunner> logger;
    private readonly ConsolidationMetrics? metrics;
    private int running;

    /// <summary>Creates the runner; <paramref name="steps"/> are sorted into <see cref="ConsolidationSteps.Order"/>.</summary>
    public ConsolidationRunner(
        IEnumerable<IConsolidationStep> steps,
        MaintenanceStore store,
        IAgentActivity activity,
        OwnerClock clock,
        TimeProvider time,
        Func<ConsolidationOptions> options,
        ConsolidationEventRecorder events,
        ILogger<ConsolidationRunner> logger,
        ConsolidationMetrics? metrics = null)
    {
        ArgumentNullException.ThrowIfNull(steps);
        this.steps = [.. steps.OrderBy(s => ConsolidationSteps.IndexOf(s.Name))];
        this.store = store;
        this.activity = activity;
        this.clock = clock;
        this.time = time;
        this.options = options;
        this.events = events;
        this.logger = logger;
        this.metrics = metrics;
    }

    private enum IdleGate
    {
        Idle,
        BusyUntilEnd,
        WindowEnded,
    }

    /// <summary>True while a run is in progress.</summary>
    public bool IsRunning => Volatile.Read(ref this.running) != 0;

    /// <summary>Runs (or resumes) the night of <paramref name="window"/>.</summary>
    public async Task<ConsolidationRunOutcome> RunAsync(NightWindow window, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (Interlocked.CompareExchange(ref this.running, 1, 0) != 0)
        {
            return ConsolidationRunOutcome.AlreadyRunning;
        }

        try
        {
            return await this.RunCoreAsync(window, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref this.running, 0);
        }
    }

    private async Task<ConsolidationRunOutcome> RunCoreAsync(NightWindow window, CancellationToken cancellationToken)
    {
        var targetDate = window.TargetDate(this.clock.Zone);
        var existing = this.store.FindRun(TaskName, targetDate);
        if (existing is { Status: MaintenanceStatuses.Completed or MaintenanceStatuses.Partial })
        {
            return ConsolidationRunOutcome.AlreadyCompleted;
        }

        long runId;
        if (existing is null)
        {
            runId = this.store.RecordRunStart(TaskName, targetDate);
        }
        else
        {
            runId = existing.Id;
            this.store.SetRunStatus(runId, MaintenanceStatuses.Running, finished: false);
        }

        this.LogRunStarted(runId, targetDate);
        var rows = this.store.ListSteps(runId).ToDictionary(r => r.Step, StringComparer.Ordinal);
        var budget = LlmBudget.For(this.options(), rows.Values.ToDictionary(r => r.Step, r => r.LlmCalls, StringComparer.Ordinal));
        var incomplete = false;
        var paused = this.options().PausedStepSet();

        foreach (var step in this.steps)
        {
            var row = rows.GetValueOrDefault(step.Name);
            if (row is { Status: MaintenanceStatuses.Done })
            {
                continue;
            }

            var stepName = step.Name;
            if (paused.Contains(stepName))
            {
                // Skipped as done for this run: no LLM call, no cursor, no budget use.
                (step as ISkippableStep)?.MarkSkippedThrough(targetDate);
                this.store.UpsertStep(runId, stepName, MaintenanceStatuses.Done, null, budget.Used(stepName), PausedCounts);
                this.LogStepSkippedPaused(stepName);
                continue;
            }
            var cursor = row is null ? this.CarriedCursor(stepName, runId) : row.Cursor;
            var counts = row?.CountsJson;
            while (true)
            {
                var gate = await this.WaitForIdleAsync(window, cancellationToken).ConfigureAwait(false);
                if (gate != IdleGate.Idle)
                {
                    var stopped = gate == IdleGate.BusyUntilEnd ? MaintenanceStatuses.SkippedBusy : MaintenanceStatuses.Paused;
                    this.store.UpsertStep(runId, stepName, stopped, cursor, budget.Used(stepName), counts);
                    return await this.FinishAsync(runId, targetDate, stopped, cancellationToken).ConfigureAwait(false);
                }

                this.store.UpsertStep(runId, stepName, MaintenanceStatuses.Running, cursor, budget.Used(stepName), counts);
                var started = this.time.GetTimestamp();
                StepResult result;
                try
                {
                    result = await step.RunAsync(new StepContext(runId, targetDate, cursor, budget, this.activity, this.clock, window), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var errorType = ex.GetType().Name;
                    this.LogStepFailed(stepName, errorType);
                    // A step that checkpointed mid-run (SetStepCursor) keeps its newer cursor.
                    cursor = this.store.ListSteps(runId).FirstOrDefault(s => s.Step == stepName)?.Cursor ?? cursor;
                    this.store.UpsertStep(runId, stepName, MaintenanceStatuses.Failed, cursor, budget.Used(stepName), counts);
                    incomplete = true;
                    break;
                }
                finally
                {
                    this.metrics?.StepDuration(stepName, this.time.GetElapsedTime(started).TotalMilliseconds);
                }

                cursor = result.Cursor;
                counts = JsonSerializer.Serialize(result.Counts);
                if (result.Status == StepStatus.Done)
                {
                    this.store.UpsertStep(runId, stepName, MaintenanceStatuses.Done, null, budget.Used(stepName), counts);
                    this.LogStepDone(stepName);
                    break;
                }

                if (result.Status == StepStatus.BudgetExhausted)
                {
                    this.store.UpsertStep(runId, stepName, MaintenanceStatuses.BudgetExhausted, cursor, budget.Used(stepName), counts);
                    this.LogStepOutOfBudget(stepName);
                    incomplete = true;
                    break;
                }

                this.store.UpsertStep(runId, stepName, MaintenanceStatuses.Paused, cursor, budget.Used(stepName), counts);
                this.LogStepPaused(stepName);
                if (!await this.DelayWithinWindowAsync(window, cancellationToken).ConfigureAwait(false))
                {
                    return await this.FinishAsync(runId, targetDate, MaintenanceStatuses.Paused, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var status = incomplete ? MaintenanceStatuses.Partial : MaintenanceStatuses.Completed;
        return await this.FinishAsync(runId, targetDate, status, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The cursor of an unfinished row of <paramref name="stepName"/> in an earlier run, or null.</summary>
    private string? CarriedCursor(string stepName, long runId)
    {
        var latest = this.store.GetLatestStep(stepName);
        return latest is not null && latest.RunId != runId && latest.Status != MaintenanceStatuses.Done ? latest.Cursor : null;
    }

    private async Task<IdleGate> WaitForIdleAsync(NightWindow window, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (this.time.GetUtcNow() >= window.End)
            {
                return IdleGate.WindowEnded;
            }

            var reason = await this.activity.CheckAsync(cancellationToken).ConfigureAwait(false);
            if (reason == BusyReason.None)
            {
                return IdleGate.Idle;
            }

            this.LogBusy(reason);
            if (!await this.DelayWithinWindowAsync(window, cancellationToken).ConfigureAwait(false))
            {
                return IdleGate.BusyUntilEnd;
            }
        }
    }

    /// <summary>Waits <see cref="BusyRecheck"/> unless that would reach the window end (then returns false).</summary>
    private async Task<bool> DelayWithinWindowAsync(NightWindow window, CancellationToken cancellationToken)
    {
        if (this.time.GetUtcNow() + BusyRecheck >= window.End)
        {
            return false;
        }

        await Task.Delay(BusyRecheck, this.time, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<ConsolidationRunOutcome> FinishAsync(long runId, DateOnly targetDate, string status, CancellationToken cancellationToken)
    {
        if (status == MaintenanceStatuses.Completed)
        {
            this.store.RecordRunSuccess(runId, TaskName, targetDate);
        }
        else
        {
            this.store.SetRunStatus(runId, status, finished: status == MaintenanceStatuses.Partial);
        }

        this.metrics?.Run(status);
        this.LogRunFinished(runId, status);
        await this.events.RunAsync(runId, targetDate, status, this.store.ListSteps(runId), cancellationToken).ConfigureAwait(false);
        return status switch
        {
            MaintenanceStatuses.Completed => ConsolidationRunOutcome.Completed,
            MaintenanceStatuses.Partial => ConsolidationRunOutcome.Partial,
            MaintenanceStatuses.SkippedBusy => ConsolidationRunOutcome.SkippedBusy,
            _ => ConsolidationRunOutcome.WindowEnded,
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] run {RunId} started for {TargetDate}")]
    private partial void LogRunStarted(long runId, DateOnly targetDate);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] run {RunId} stopped: {Status}")]
    private partial void LogRunFinished(long runId, string status);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] agent busy ({Reason}); re-checking in 10 minutes")]
    private partial void LogBusy(BusyReason reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] step {Step} done")]
    private partial void LogStepDone(string step);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] step {Step} paused by configuration (pausedSteps); skipped")]
    private partial void LogStepSkippedPaused(string step);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] step {Step} paused")]
    private partial void LogStepPaused(string step);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] step {Step} out of LLM budget")]
    private partial void LogStepOutOfBudget(string step);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[consolidation] step {Step} failed: {ErrorType}")]
    private partial void LogStepFailed(string step, string errorType);
}
