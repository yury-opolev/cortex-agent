using Cortex.Contained.Agent.Host.Outbound;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>
/// Reply bookkeeping of one turn (spec Part B): whether the owner is owed an outcome, and what the turn has done
/// about it. Shared through <see cref="Tools.ToolExecutionContext.Reply"/>; mutated only on the turn's lane (tool calls
/// run sequentially).
/// </summary>
public sealed class ReplyObligation
{
    private readonly List<string> merged = [];
    private readonly bool enforced;
    private int outcomeClaimed;

    /// <summary>Creates the obligation of one turn.</summary>
    /// <param name="directed">The turn answers a directed owner message.</param>
    /// <param name="enforced">The reply rule is enabled.</param>
    /// <param name="userMessageRowId">Stored row of the directed message (causation of <c>reply_outcome</c>); 0 when none.</param>
    public ReplyObligation(bool directed, bool enforced, long userMessageRowId = 0)
    {
        this.enforced = enforced;
        this.Directed = directed;
        this.Required = directed && enforced;
        this.UserMessageRowId = userMessageRowId;
    }

    /// <summary>The turn answers a directed owner message.</summary>
    public bool Directed { get; private set; }

    /// <summary>Directed and the reply rule is on: outcome recording applies.</summary>
    public bool Required { get; private set; }

    /// <summary>The directed message the outcome is recorded under when it differs from the turn's own (an upgraded turn); null otherwise.</summary>
    public string? OutcomeCorrelationId { get; private set; }

    /// <summary>The turn is not directed but the reply rule is on, so a merged directed message can take it over.</summary>
    public bool CanUpgrade => !this.Required && this.enforced;

    /// <summary>
    /// A directed owner message was merged into a turn that had no obligation (a subagent completion): the turn now owes
    /// that message a reply, and its outcome is recorded under <paramref name="correlationId"/>.
    /// </summary>
    /// <param name="correlationId">The merged directed message.</param>
    public void UpgradeToDirected(string correlationId)
    {
        this.Directed = true;
        this.Required = true;
        this.OutcomeCorrelationId = correlationId;
    }

    /// <summary>Stored row of the directed message; 0 when none.</summary>
    public long UserMessageRowId { get; }

    /// <summary>The turn's reply send, once made.</summary>
    public OutboxResult? Reply { get; private set; }

    /// <summary>LLM calls made by the turn.</summary>
    public int Rounds { get; private set; }

    /// <summary>Correlation ids of directed messages merged into this turn mid-flight.</summary>
    public IReadOnlyList<string> MergedCorrelationIds => this.merged;

    /// <summary>Records the reply send.</summary>
    /// <param name="result">The send result.</param>
    public void MarkReplied(OutboxResult result) => this.Reply = result;

    /// <summary>Counts one LLM call.</summary>
    public void CountRound() => this.Rounds++;

    /// <summary>A directed message was merged into this turn.</summary>
    /// <param name="correlationId">The merged message's correlation id.</param>
    public void AddMerged(string correlationId) => this.merged.Add(correlationId);

    /// <summary>True exactly once: the caller records the turn's outcome.</summary>
    public bool TryClaimOutcome() => Interlocked.Exchange(ref this.outcomeClaimed, 1) == 0;
}
