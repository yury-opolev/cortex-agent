using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Conversation access for the nightly digest refresh (implemented by <c>AgentRuntime</c>).</summary>
public interface IConversationMaintenance
{
    /// <summary>In-memory conversations that persist a digest, are not generating and were last changed at or before <paramref name="idleBefore"/>, in ordinal id order.</summary>
    IReadOnlyList<string> ListIdleConversations(DateTimeOffset idleBefore);

    /// <summary>Messages beyond the recent window of <paramref name="conversationId"/> (0 when there is no session).</summary>
    int CountEvictableMessages(string conversationId);

    /// <summary>Compacts <paramref name="conversationId"/> unless it is busy; see <see cref="MaintenanceCompactionOutcome"/>.</summary>
    Task<MaintenanceCompactionOutcome> CompactForMaintenanceAsync(string conversationId, int minSegmentMessages, CancellationToken cancellationToken);
}
