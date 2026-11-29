using System.Globalization;
using Cortex.Contained.Agent.Host.Scheduler;
using Cortex.Contained.Contracts.Config;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>Scheduled tasks due within <c>DueSoonHours</c> and tasks that fired within <c>RecentHours</c>.</summary>
public sealed class ScheduledTasksProjection : IStateProjection
{
    private readonly IScheduledTaskReader tasks;
    private readonly IOptionsMonitor<StateSnapshotConfig> options;

    /// <summary>Creates the projection.</summary>
    public ScheduledTasksProjection(IScheduledTaskReader tasks, IOptionsMonitor<StateSnapshotConfig> options)
    {
        this.tasks = tasks;
        this.options = options;
    }

    /// <inheritdoc />
    public string Name => "scheduled";

    /// <inheritdoc />
    public int Order => 30;

    /// <inheritdoc />
    public int BudgetChars => 500;

    /// <inheritdoc />
    public ValueTask<StateSection?> RenderAsync(StateContext context, int budgetChars, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var config = this.options.CurrentValue;
        var now = context.Now;
        var zone = context.Clock.Zone;
        var dueBy = now.AddHours(config.DueSoonHours);
        var lines = new List<string>();

        foreach (var task in this.tasks.GetActive().Where(t => t.NextExecutionUtc <= dueBy).OrderBy(t => t.NextExecutionUtc))
        {
            var recurrence = string.IsNullOrWhiteSpace(task.CronExpression) ? "once" : "cron " + task.CronExpression.Trim();
            var target = string.IsNullOrWhiteSpace(task.ChannelId) ? string.Empty : " · → " + task.ChannelId;
            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"[{PromptText.Sanitize(task.Id)}] \"{PromptText.Sanitize(task.Description)}\" next {StateTime.Clock(task.NextExecutionUtc, now, zone)} ({StateTime.Relative(task.NextExecutionUtc, now)}) · {recurrence}{target}"));
        }

        foreach (var task in this.tasks.GetRecentlyExecuted(now.AddHours(-config.RecentHours)))
        {
            if (task.LastExecutedAtUtc is not { } fired)
            {
                continue;
            }

            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"[{PromptText.Sanitize(task.Id)}] \"{PromptText.Sanitize(task.Description)}\" fired {StateTime.Clock(fired, now, zone)} ({StateTime.Relative(fired, now)}) ×{task.ExecutionCount}"));
        }

        if (lines.Count == 0)
        {
            return ValueTask.FromResult<StateSection?>(null);
        }

        var (body, omitted) = StateLines.Fit(lines, budgetChars, config.MaxItemsPerSection);
        return ValueTask.FromResult<StateSection?>(new StateSection(this.Name, body, omitted));
    }
}
