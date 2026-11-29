using System.Globalization;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tools;

/// <summary>
/// Production <see cref="IProactiveMessageDispatcher"/>: a thin adapter over <see cref="IOutbox"/>. The message row is
/// stored before the send; the tool loop's <see cref="ToolExecutionContext.ProactiveMessages"/> gets the record only when
/// the send reached the Bridge (or is unconfirmed), so the agent never "remembers" an undelivered utterance.
/// </summary>
internal sealed partial class ProactiveMessageDispatcher : IProactiveMessageDispatcher
{
    private readonly IOutbox outbox;
    private readonly ILogger<ProactiveMessageDispatcher> logger;

    public ProactiveMessageDispatcher(IOutbox outbox, ILogger<ProactiveMessageDispatcher> logger)
    {
        this.outbox = outbox;
        this.logger = logger;
    }

    /// <summary>Convenience overload (tests): a durable outbox (no policy) over <paramref name="messageStore"/> and the accessor's Bridge.</summary>
    public ProactiveMessageDispatcher(BridgeClientAccessor bridgeClientAccessor, MessageStore messageStore, ILogger<ProactiveMessageDispatcher> logger, DeliveryRecorder? deliveries = null)
        : this(
            new Outbox(
                messageStore,
                messageStore,
                new BridgeOutboundTransport(() => bridgeClientAccessor.Client, () => bridgeClientAccessor.SupportsDeliveryReports, static () => new OutboxOptions(), TimeProvider.System),
                static () => new OutboxOptions(),
                TimeProvider.System,
                NullLogger<Outbox>.Instance,
                deliveries),
            logger)
    {
    }

    /// <inheritdoc/>
    public async Task<ProactiveDispatchResult> DispatchAsync(
        string channelId,
        string text,
        ToolExecutionContext? context,
        CancellationToken cancellationToken,
        IReadOnlyList<Contracts.Messages.MediaAttachment>? attachments = null,
        OutboundKind kind = OutboundKind.Proactive,
        NotifyHints? notify = null)
    {
        if (string.IsNullOrWhiteSpace(channelId))
        {
            return new ProactiveDispatchResult { Success = false, Error = "channelId is required." };
        }

        var hasAttachments = attachments is { Count: > 0 };

        // Text is optional when at least one attachment is present (image-only send).
        if (string.IsNullOrWhiteSpace(text) && !hasAttachments)
        {
            return new ProactiveDispatchResult { Success = false, Error = "text is required." };
        }

        // History marker: chat UI + the agent's deferred-injection record only carry text,
        // so annotate with the attachment file names (or a placeholder when text is empty)
        // so a sent image is visible in history rather than silently absent.
        var historyText = hasAttachments ? AppendAttachmentMarker(text, attachments!) : text;
        var run = RunScope.Current;
        var result = await this.outbox.SendAsync(
            new OutboundRequest
            {
                Kind = kind,
                ChannelId = channelId,
                IdempotencyKey = IdempotencyKeyFor(kind, channelId, run?.RunId, context),
                Text = text,
                PersistText = historyText,
                Attachments = hasAttachments ? attachments : null,
                CorrelationId = context?.CorrelationId ?? Guid.NewGuid().ToString("N"),
                Category = MessageCategory.Proactive,
                DedupScope = OutboundContent.ScopeFor(run),
                Urgent = notify?.Urgent ?? false,
                OwnerRequested = run is { AuthorKind: AuthorKinds.Main } && context?.Reply.Directed == true,
                UrgentReason = notify?.UrgentReason,
                NotifyExpiresAfter = notify?.ExpiresInMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null,
            },
            cancellationToken).ConfigureAwait(false);

        if (result.Governance is not null)
        {
            // Queued for a digest, muted or expired: nothing to retry and nothing to inject (the owner has not seen it).
            this.LogDispatchGoverned(channelId, result.Governance);
            return new ProactiveDispatchResult { Success = true, Note = result.GovernanceNote };
        }

        if (result.ReachedOrUnconfirmed && !result.Replayed)
        {
            // Deferred injection into the target session (AgentRuntime drains it after the tool loop).
            context?.ProactiveMessages.Add(new ProactiveMessageRecord
            {
                ChannelId = channelId,
                Text = historyText,
                OperationId = result.OperationId,
                DeliveredAt = result.AttemptedAt,
            });
        }

        switch (result.State)
        {
            case OutboxState.Sent or OutboxState.Delivered:
                this.LogDispatchSucceeded(channelId, result.ConversationId);
                return new ProactiveDispatchResult
                {
                    Success = true,
                    ConversationId = result.ConversationId,
                    Note = result.GovernanceNote,
                    GroundingNote = Events.Grounding.GroundingRenderer.ToolResultNote(result.Grounding, historyText),
                };
            case OutboxState.Ambiguous:
                this.LogDispatchFailed(channelId, "unconfirmed");
                return new ProactiveDispatchResult
                {
                    Success = false,
                    Unconfirmed = true,
                    Error = $"Delivery unconfirmed ({result.OutboxId}): {result.Reason ?? result.ErrorClass ?? "no answer from the Bridge"}. "
                        + "It may have arrived; resend only if it matters — an identical message within the dedup window is blocked.",
                };
            case OutboxState.Pending:
                return new ProactiveDispatchResult
                {
                    Success = false,
                    Error = string.Create(CultureInfo.InvariantCulture, $"Bridge is not connected; the message is queued as {result.OutboxId} and will be sent when it reconnects (expires {result.ExpiresAt:HH:mm} UTC)."),
                };
            case OutboxState.Suppressed:
                this.LogDispatchFailed(channelId, "suppressed");
                return new ProactiveDispatchResult { Success = false, Error = result.Rejection ?? "Not sent." };
            default:
                var reason = result.Reason ?? result.ErrorClass ?? "(unspecified)";
                this.LogDispatchFailed(channelId, reason);
                return new ProactiveDispatchResult { Success = false, Error = $"Failed to send message: {reason}" };
        }
    }

    /// <summary>Idempotency key (D11): per tool call for <c>send_message</c>, per run+channel for greetings.</summary>
    internal static string IdempotencyKeyFor(OutboundKind kind, string channelId, string? runId, ToolExecutionContext? context) => kind switch
    {
        OutboundKind.Greeting when runId is not null => $"greeting:{runId}:{channelId}",
        OutboundKind.Proactive when runId is not null && context?.ToolCallId is { } callId =>
            string.Create(CultureInfo.InvariantCulture, $"proactive:{runId}:{context.ToolRound}:{callId}"),
        _ => $"{kind.ToWire()}:{Guid.NewGuid():N}",
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "proactive_dispatch succeeded: channel={ChannelId} conversation={ConversationId}")]
    private partial void LogDispatchSucceeded(string channelId, string? conversationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "proactive_dispatch governed: channel={ChannelId} outcome={Outcome}")]
    private partial void LogDispatchGoverned(string channelId, string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "proactive_dispatch failed: channel={ChannelId} reason={Reason}")]
    private partial void LogDispatchFailed(string channelId, string reason);

    /// <summary>
    /// Annotate persisted/history text with the attachment file names so a sent image
    /// is visible in chat history (which carries text only). When the caption is empty
    /// the marker stands alone (e.g. <c>"[image: chart.png]"</c>).
    /// </summary>
    private static string AppendAttachmentMarker(string text, IReadOnlyList<Contracts.Messages.MediaAttachment> attachments)
    {
        var names = string.Join(", ", attachments.Select(a => a.FileName ?? "image"));
        var marker = $"[image: {names}]";
        return string.IsNullOrWhiteSpace(text) ? marker : $"{text} {marker}";
    }
}
