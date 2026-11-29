using System.Globalization;
using Cortex.Contained.Contracts.Config;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>Active background tasks and those that finished within <c>RecentHours</c>.</summary>
public sealed class SubagentsProjection : IStateProjection
{
    /// <summary>Newest tasks scanned for recently finished ones.</summary>
    internal const int RecentScanLimit = 50;

    private readonly ISubagentStateReader store;
    private readonly IOptionsMonitor<StateSnapshotConfig> options;

    /// <summary>Creates the projection.</summary>
    public SubagentsProjection(ISubagentStateReader store, IOptionsMonitor<StateSnapshotConfig> options)
    {
        this.store = store;
        this.options = options;
    }

    /// <inheritdoc />
    public string Name => "subagents";

    /// <inheritdoc />
    public int Order => 40;

    /// <inheritdoc />
    public int BudgetChars => 500;

    /// <inheritdoc />
    public ValueTask<StateSection?> RenderAsync(StateContext context, int budgetChars, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var config = this.options.CurrentValue;
        var now = context.Now;
        var lines = new List<string>();

        foreach (var task in this.store.GetActive())
        {
            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"[{PromptText.Sanitize(task.TaskId)}] \"{PromptText.Sanitize(task.Description)}\" {task.State.ToStorageValue()} {StateTime.Span(now - task.CreatedAt)}")
                + FormatGoalState(task));
        }

        var since = now.AddHours(-config.RecentHours);
        var finished = this.store.GetRecent(RecentScanLimit, includeTerminal: true)
            .Where(t => t.State is SubagentTaskState.Completed or SubagentTaskState.Failed or SubagentTaskState.Cancelled
                && t.CompletedAt is { } done && done >= since)
            .OrderByDescending(t => t.CompletedAt);
        foreach (var task in finished)
        {
            var notified = task.NotificationState == SubagentNotificationState.Delivered ? "yes" : "no";
            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"[{PromptText.Sanitize(task.TaskId)}] \"{PromptText.Sanitize(task.Description)}\" {task.State.ToStorageValue()} {StateTime.Relative(task.CompletedAt!.Value, now)} · notified {notified}"));
        }

        if (lines.Count == 0)
        {
            return ValueTask.FromResult<StateSection?>(null);
        }

        var (body, omitted) = StateLines.Fit(lines, budgetChars, config.MaxItemsPerSection);
        return ValueTask.FromResult<StateSection?>(new StateSection(this.Name, body, omitted));
    }

    /// <summary>
    /// Goal state for an autonomous run, appended to its line: the main agent's standing view of a
    /// run it cannot otherwise see (moved verbatim from <c>PromptAssembler</c>).
    /// </summary>
    internal static string FormatGoalState(SubagentTask task)
    {
        if (string.IsNullOrWhiteSpace(task.Goal))
        {
            return string.Empty;
        }

        var parts = new List<string> { $"goal: \"{PromptText.Sanitize(task.Goal)}\"" };

        if (task.GoalMaxContinuations is { } continuationLimit)
        {
            parts.Add($"{task.GoalConsumedContinuations}/{continuationLimit} continuations");
        }
        else if (task.GoalConsumedContinuations > 0)
        {
            parts.Add($"{task.GoalConsumedContinuations} continuations");
        }

        if (task.GoalMaxDuration is { } durationLimit)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{task.GoalConsumedElapsed:g} of {durationLimit:g} used"));
        }

        return " — autonomous [" + string.Join(", ", parts) + "]";
    }
}
