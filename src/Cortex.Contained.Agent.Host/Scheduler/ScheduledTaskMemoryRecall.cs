using System.Diagnostics;
using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.Scheduler;

/// <summary>Recalls the memories relevant to a scheduled task's run.</summary>
public interface IScheduledTaskRecall
{
    /// <summary>The memories for this run of <paramref name="task"/>; empty when recall is off, not allowed, fails or times out. Never throws.</summary>
    Task<IReadOnlyList<RecalledMemory>> RecallAsync(ScheduledTask task, CancellationToken cancellationToken);
}

/// <summary>
/// Goal-picked memories for a scheduled run, looked up fresh at every run through the shared <see cref="IGoalMemoryRecall"/>
/// (the subagent recall). Only for tasks created on a private channel while memory is enabled; bounded by a timeout;
/// any failure means the run goes ahead without recalled memories. Logs carry counts and durations only.
/// </summary>
internal sealed partial class ScheduledTaskMemoryRecall : IScheduledTaskRecall
{
    /// <summary>Default bound on one run's recall (two LLM calls and up to five lookups).</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private readonly Func<IGoalMemoryRecall> recall;
    private readonly Func<bool> memoryEnabled;
    private readonly Func<string?, bool> isPrivateOrigin;
    private readonly ILogger<ScheduledTaskMemoryRecall> logger;
    private readonly TimeSpan timeout;

    /// <param name="recall">Resolved at the first run, so the scheduler does not pull the memory stack in at startup.</param>
    /// <param name="memoryEnabled">The owner's memory switch.</param>
    /// <param name="isPrivateOrigin">The private-channel predicate shared with working memory and the memory index.</param>
    public ScheduledTaskMemoryRecall(
        Func<IGoalMemoryRecall> recall,
        Func<bool> memoryEnabled,
        Func<string?, bool> isPrivateOrigin,
        ILogger<ScheduledTaskMemoryRecall> logger,
        TimeSpan? timeout = null)
    {
        this.recall = recall;
        this.memoryEnabled = memoryEnabled;
        this.isPrivateOrigin = isPrivateOrigin;
        this.logger = logger;
        this.timeout = timeout ?? DefaultTimeout;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RecalledMemory>> RecallAsync(ScheduledTask task, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            if (!this.memoryEnabled())
            {
                this.LogSkipped(task.Id, "memory_disabled");
                return [];
            }

            if (!this.isPrivateOrigin(task.OriginChannelId))
            {
                this.LogSkipped(task.Id, "origin_not_private");
                return [];
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(this.timeout);

            // WaitAsync bounds the run even if a lookup ignores cancellation.
            var memories = await this.recall().RecallAsync(BuildGoal(task), "scheduled", cts.Token)
                .WaitAsync(this.timeout, cancellationToken).ConfigureAwait(false);
            var elapsedMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            this.LogRecalled(task.Id, memories.Count, elapsedMs);
            return memories;
        }
#pragma warning disable CA1031 // Recall is optional: a scheduled task must never fail or wait because of it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var elapsedMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            this.LogFailed(task.Id, ex.GetType().Name, elapsedMs);
            return [];
        }
    }

    /// <summary>The goal the memories are picked for: the task's description, instructions and background note.</summary>
    internal static string BuildGoal(ScheduledTask task) =>
        string.IsNullOrWhiteSpace(task.Background)
            ? $"{task.Description}\n{task.MessageText}"
            : $"{task.Description}\n{task.MessageText}\n\nBackground: {task.Background}";

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduled task {TaskId}: memory recall skipped ({Reason})")]
    private partial void LogSkipped(string taskId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduled task {TaskId}: recalled {Count} memories in {ElapsedMs} ms")]
    private partial void LogRecalled(string taskId, int count, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled task {TaskId}: memory recall failed ({ErrorType}) after {ElapsedMs} ms; running without it")]
    private partial void LogFailed(string taskId, string errorType, long elapsedMs);
}
