using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Agent.Host.Tools;

/// <summary>
/// Shared abstraction for "push a proactive (agent-initiated) message to a channel
/// via the Bridge." Used by tools that deliver content the agent originated rather
/// than responding to a user message (e.g. <c>send_message</c>, <c>transfer_session</c>).
/// <para>
/// Behind the dispatcher, the Bridge handles delivery, including the
/// voice-ring/invite fallback when the target is a voice channel and the user
/// isn't currently present (see the Discord channel's <c>ProactiveVoiceCoordinator</c>).
/// Callers do not need to check channel readiness — the dispatcher always tries,
/// and the Bridge produces a sensible delivery regardless of presence.
/// </para>
/// </summary>
internal interface IProactiveMessageDispatcher
{
    /// <summary>
    /// Push <paramref name="text"/> to <paramref name="channelId"/> via the Bridge.
    /// Stores the message and sends it through the outbox; records it to <paramref name="context"/> (so
    /// AgentRuntime can inject it into the target session's history after the tool
    /// loop completes) only when it reached the Bridge or may have (unconfirmed).
    /// </summary>
    /// <param name="channelId">Canonical target channel id (e.g. <c>voice-default</c>).</param>
    /// <param name="text">Message body. Must be non-empty.</param>
    /// <param name="context">
    /// Tool execution context for deferred-injection bookkeeping. Pass <c>null</c>
    /// when dispatching from a path that has no tool loop (in which case the
    /// receiving session's history won't get an automatic agent-side echo).
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="attachments">
    /// Optional media attachments (e.g. images) to deliver alongside the text. When
    /// present, <paramref name="text"/> may be empty. Forwarded to the channel via
    /// <see cref="Contracts.Hub.ProactiveMessage.Attachments"/>.
    /// </param>
    /// <param name="kind">
    /// <see cref="OutboundKind.Proactive"/> (send_message) or <see cref="OutboundKind.Greeting"/> (transfer);
    /// decides the idempotency key and policy.
    /// </param>
    /// <param name="notify">Governance hints (urgency, expiry); null = none.</param>
    Task<ProactiveDispatchResult> DispatchAsync(
        string channelId,
        string text,
        ToolExecutionContext? context,
        CancellationToken cancellationToken,
        IReadOnlyList<MediaAttachment>? attachments = null,
        OutboundKind kind = OutboundKind.Proactive,
        NotifyHints? notify = null);
}

/// <summary>Outcome of an <see cref="IProactiveMessageDispatcher.DispatchAsync"/> call.</summary>
internal sealed record ProactiveDispatchResult
{
    /// <summary>Whether the dispatch was accepted by the Bridge.</summary>
    public required bool Success { get; init; }

    /// <summary>
    /// Error string when <see cref="Success"/> is false. Either a hard reason
    /// (<c>"Bridge is not connected"</c>) or the Bridge-supplied failure detail
    /// (<c>"Failed to send message: channel not found"</c>).
    /// </summary>
    public string? Error { get; init; }

    /// <summary>
    /// Conversation id assigned by the Bridge on success, when one is available.
    /// Useful for correlating proactive messages with downstream events.
    /// </summary>
    public string? ConversationId { get; init; }

    /// <summary>The send may have arrived but the Bridge did not confirm it (outbox state <c>ambiguous</c>).</summary>
    public bool Unconfirmed { get; init; }

    /// <summary>
    /// Governance text to return to the model instead of "Message sent" (queued, muted, expired, or an urgent send
    /// governed as normal). A queued/muted/expired send is still <see cref="Success"/>: the producer must not retry.
    /// </summary>
    public string? Note { get; init; }

    /// <summary>Grounding labels of the sent text for the sender's tool result (<c>Grounding: 3 found …</c>), or null.</summary>
    public string? GroundingNote { get; init; }
}
