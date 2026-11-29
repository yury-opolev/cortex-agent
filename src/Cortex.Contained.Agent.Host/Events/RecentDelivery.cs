namespace Cortex.Contained.Agent.Host.Events;

/// <summary>State of a send as shown in the state snapshot.</summary>
public static class DeliveryStates
{
    /// <summary>The Bridge answered and delivered it.</summary>
    public const string Acknowledged = "acknowledged";

    /// <summary>The Bridge answered and did not deliver it.</summary>
    public const string Rejected = "rejected";

    /// <summary>Transport failure, or no answer recorded yet.</summary>
    public const string Unknown = "unknown";
}

/// <summary>One recent send (content-free), newest first in <see cref="IEventLog.ListRecentDeliveriesAsync"/>.</summary>
/// <param name="OperationId">The send operation (<c>op_…</c>).</param>
/// <param name="AttemptedAt">When the send was attempted.</param>
/// <param name="ChannelId">Target channel.</param>
/// <param name="Via"><c>proactive</c> or <c>reply</c>.</param>
/// <param name="AuthorKind">Who sent it (<see cref="AuthorKinds"/>).</param>
/// <param name="AuthorId">Task or subagent id, when there is one.</param>
/// <param name="Producer">The run's label (e.g. a scheduled task's description), when recorded.</param>
/// <param name="AttemptEventId">Evidence id of the <c>delivery_attempted</c> event.</param>
/// <param name="EvidenceCount">Tool-result evidence ids linked from the attempt.</param>
/// <param name="State">See <see cref="DeliveryStates"/>.</param>
/// <param name="Grounding">Label counts of the first attempt, when it was labelled.</param>
public sealed record RecentDelivery(
    string OperationId,
    DateTimeOffset AttemptedAt,
    string? ChannelId,
    string Via,
    string AuthorKind,
    string? AuthorId,
    string? Producer,
    string AttemptEventId,
    int EvidenceCount,
    string State,
    DeliveryGroundingCounts? Grounding = null);

/// <summary>Grounding label counts of a delivery (from <c>delivery_attempted.grounding.counts</c>).</summary>
/// <param name="Grounded">Values found in the run's data.</param>
/// <param name="Owner">Values stated by the owner.</param>
/// <param name="Ungrounded">Values not found.</param>
/// <param name="Partial">The run's evidence was incomplete.</param>
public sealed record DeliveryGroundingCounts(int Grounded, int Owner, int Ungrounded, bool Partial);
