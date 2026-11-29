using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>One send a producer hands to <see cref="IOutbox"/>.</summary>
public sealed record OutboundRequest
{
    /// <summary>What is sent.</summary>
    public required OutboundKind Kind { get; init; }

    /// <summary>Channel the payload row is stored under and the policy is applied to.</summary>
    public required string ChannelId { get; init; }

    /// <summary>Bridge routing id (reply conversation id / scheduled task id); null for proactive sends.</summary>
    public string? ConversationId { get; init; }

    /// <summary>Unique per logical send; a repeated key returns the first row's result without resending.</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>Text sent to the Bridge.</summary>
    public required string Text { get; init; }

    /// <summary>Text stored in <c>Messages</c> when it differs from <see cref="Text"/> (attachment marker, error prefix, barge-in).</summary>
    public string? PersistText { get; init; }

    /// <summary>Media attachments (proactive sends).</summary>
    public IReadOnlyList<MediaAttachment>? Attachments { get; init; }

    /// <summary>The producing turn's correlation id.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Category of the stored payload row.</summary>
    public MessageCategory Category { get; init; } = MessageCategory.Normal;

    /// <summary><c>Messages.MessageId</c>; a new id when null.</summary>
    public string? MessageId { get; init; }

    /// <summary>Dedup scope for policy-gated kinds: <c>conversation</c> or <c>firing:{runId}</c>.</summary>
    public string? DedupScope { get; init; }

    /// <summary>Governance: send as urgent (bypasses quiet hours and the budget; counts toward the urgent quota).</summary>
    public bool Urgent { get; init; }

    /// <summary>Governance: sent from a main-agent run answering a directed owner message; the owner asked for it, so it bypasses quiet hours, the budget and mutes without using the urgent quota.</summary>
    public bool OwnerRequested { get; init; }

    /// <summary>Governance: an <c>UrgentReasons</c> value when <see cref="Urgent"/>.</summary>
    public string? UrgentReason { get; init; }

    /// <summary>Governance: drop the send when it cannot be delivered within this time (<c>send_message expiresInMinutes</c>).</summary>
    public TimeSpan? NotifyExpiresAfter { get; init; }

    /// <summary>Transport hints.</summary>
    public OutboundHints Hints { get; init; } = new();

    /// <summary>Precomputed grounding labels (digests re-base their items' labels); in memory only.</summary>
    public Events.Grounding.GroundingResult? Grounding { get; init; }
}

/// <summary>Per-kind transport details that do not belong in <c>Messages</c>.</summary>
public sealed record OutboundHints
{
    /// <summary>Pre-tool narration (web UI thinking lane).</summary>
    public bool IsThinking { get; init; }

    /// <summary>Token usage reported with a reply.</summary>
    public TokenUsage? Usage { get; init; }

    /// <summary>Sequence number of the closing chunk of a streamed reply.</summary>
    public int SequenceNumber { get; init; }

    /// <summary>Voice turn: voice expiry, never retried.</summary>
    public bool IsVoice { get; init; }

    /// <summary>Instruction text of a task record.</summary>
    public string? InstructionText { get; init; }

    /// <summary>When set, a notice is sent through <c>OnError</c> with this code.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Raw provider error text for <c>OnError.Detail</c>; in memory only, never persisted.</summary>
    public string? ErrorDetail { get; init; }

    /// <summary>The reply was barge-in interrupted before it was persisted.</summary>
    public bool Interrupted { get; init; }
}
