using Cortex.Contained.Contracts.Config;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>The conversation's persistent todo lists (<see cref="TodoParser.FormatSummary"/> lines).</summary>
public sealed class PlansProjection : IStateProjection
{
    private readonly ITodoStore todos;
    private readonly IOptionsMonitor<StateSnapshotConfig> options;

    /// <summary>Creates the projection over the persistent (main-agent) todo store.</summary>
    public PlansProjection(ITodoStore todos, IOptionsMonitor<StateSnapshotConfig> options)
    {
        this.todos = todos;
        this.options = options;
    }

    /// <inheritdoc />
    public string Name => "plans";

    /// <inheritdoc />
    public int Order => 50;

    /// <inheritdoc />
    public int BudgetChars => 400;

    /// <inheritdoc />
    public ValueTask<StateSection?> RenderAsync(StateContext context, int budgetChars, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var summaries = this.todos.GetSummaries(context.ConversationId);
        if (summaries.Count == 0)
        {
            return ValueTask.FromResult<StateSection?>(null);
        }

        var lines = summaries
            .Select(s => TodoParser.FormatSummary(s with { Name = PromptText.Sanitize(s.Name) }))
            .ToList();
        var (body, omitted) = StateLines.Fit(lines, budgetChars, this.options.CurrentValue.MaxItemsPerSection);
        return ValueTask.FromResult<StateSection?>(new StateSection(this.Name, body, omitted));
    }
}
