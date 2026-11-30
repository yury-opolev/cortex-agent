namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>
/// A deterministic view of one store for the per-call state snapshot. Ids and short labels only;
/// agent-authored text goes through <see cref="PromptText.Sanitize"/>.
/// </summary>
public interface IStateProjection
{
    /// <summary>Stable name, used as the section label and in logs.</summary>
    string Name { get; }

    /// <summary>Ascending render order; the highest order is dropped first when over budget.</summary>
    int Order { get; }

    /// <summary>Character budget of this section.</summary>
    int BudgetChars { get; }

    /// <summary>Renders the section, or null when there is nothing to say.</summary>
    ValueTask<StateSection?> RenderAsync(StateContext context, int budgetChars, CancellationToken cancellationToken);
}
