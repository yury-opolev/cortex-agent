namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>Part B (spec "smaller verbatim window"): is a conversation over the soft budget?</summary>
internal static class RecentWindowPolicy
{
    /// <summary>Smallest evicted segment worth a merge (the maintenance minimum).</summary>
    internal const int MinSegmentMessages = 4;

    /// <summary>How long the lane waits for a pending working-memory update before compacting (else: next turn).</summary>
    internal static readonly TimeSpan WorkingMemoryLagWait = TimeSpan.FromSeconds(30);

    /// <summary>True for a digest-persisting, non-subagent conversation whose history estimate exceeds <paramref name="budgetTokens"/>.</summary>
    internal static bool IsOverBudget(AgentSession session, int budgetTokens) =>
        session.PersistsDigest
        && session.MessageCount > 0
        && !SubagentConversationIds.IsSubagentConversation(session.ConversationId)
        && TokenEstimator.EstimateTokens(session.GetHistory()) > budgetTokens;
}
