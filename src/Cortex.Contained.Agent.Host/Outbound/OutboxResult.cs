namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>What happened to one send.</summary>
/// <param name="OutboxId">Row id; null in passthrough mode.</param>
/// <param name="State">State after the inline dispatch.</param>
/// <param name="MessageRowId">Payload row; null when nothing was stored.</param>
public sealed record OutboxResult(string? OutboxId, OutboxState State, long? MessageRowId)
{
    /// <summary>Conversation id the Bridge delivered a proactive message to.</summary>
    public string? ConversationId { get; init; }

    /// <summary>Send operation (<c>op_…</c>) backing the delivery report.</summary>
    public string? OperationId { get; init; }

    /// <summary>When the (last) attempt started.</summary>
    public DateTimeOffset AttemptedAt { get; init; }

    /// <summary>Row expiry.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Agent-facing explanation for a suppressed send.</summary>
    public string? Rejection { get; init; }

    /// <summary>Error class (never provider text).</summary>
    public string? ErrorClass { get; init; }

    /// <summary>Truncated transport reason for tool results only; never persisted.</summary>
    public string? Reason { get; init; }

    /// <summary>The idempotency key already existed; nothing was sent now.</summary>
    public bool Replayed { get; init; }

    /// <summary>Governance outcome: null (not governed, or sent), <c>queued</c>, <c>muted</c> or <c>expired</c>.</summary>
    public string? Governance { get; init; }

    /// <summary>Queue item (<c>nq_…</c>) of a queued send.</summary>
    public string? QueueId { get; init; }

    /// <summary>When a queued send will be released.</summary>
    public DateTimeOffset? ReleaseAt { get; init; }

    /// <summary>Agent-facing governance text (queued, muted, expired, or an urgent send governed as normal).</summary>
    public string? GovernanceNote { get; init; }

    /// <summary>Grounding labels of the sent text (in memory; the sender's tool result shows them).</summary>
    public Events.Grounding.GroundingResult? Grounding { get; init; }

    /// <summary>The Bridge accepted the send (<c>sent</c> or <c>delivered</c>).</summary>
    public bool Reached => this.State is OutboxState.Sent or OutboxState.Delivered;

    /// <summary>Reached, or may have reached (<c>ambiguous</c>).</summary>
    public bool ReachedOrUnconfirmed => this.Reached || this.State == OutboxState.Ambiguous;
}
