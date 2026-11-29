using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>
/// The kill-switch path (<c>Agent:Outbox:Enabled=false</c>) and the runtime default when no durable outbox is
/// wired: today's behaviour — send first, persist only when the send reached the Bridge, legacy delivery events,
/// no <c>Outbox</c> row. A transport failure is returned as <see cref="OutboxState.Ambiguous"/>/<see cref="OutboxState.Failed"/>.
/// </summary>
internal sealed class PassthroughOutbox : IOutbox
{
    private readonly IOutboundTransport transport;
    private readonly IMessageStore messageStore;
    private readonly TimeProvider time;
    private readonly DeliveryRecorder? deliveries;
    private readonly DeliveryGrounding? grounding;

    public PassthroughOutbox(IOutboundTransport transport, IMessageStore messageStore, TimeProvider time, DeliveryRecorder? deliveries = null, DeliveryGrounding? grounding = null)
    {
        this.transport = transport;
        this.messageStore = messageStore;
        this.time = time;
        this.deliveries = deliveries;
        this.grounding = grounding;
    }

    /// <inheritdoc />
    public async Task<OutboxResult> SendAsync(OutboundRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var messageId = request.MessageId ?? Guid.NewGuid().ToString("N");
        var records = this.deliveries is not null && request.Kind != OutboundKind.TaskRecord;
        var grounding = request.Grounding ?? this.grounding?.Compute(request);
        var attempt = records
            ? await this.deliveries!.AttemptAsync(request.ChannelId, request.Kind.Via(), grounding is null ? null : GroundingSpanCodec.Encode(grounding), cancellationToken).ConfigureAwait(false)
            : null;

        var envelope = new OutboxEnvelope(null, request.Kind, request.ChannelId, request.ConversationId, request.CorrelationId, request.Text, OutboxExtra.From(request, messageId))
        {
            ErrorDetail = request.Hints.ErrorDetail,
        };
        var outcome = await this.transport.SendAsync(envelope, CancellationToken.None).ConfigureAwait(false);
        var state = outcome.Result switch
        {
            TransportResult.Delivered => OutboxState.Delivered,
            TransportResult.Sent => OutboxState.Sent,
            TransportResult.Ambiguous => OutboxState.Ambiguous,
            _ => OutboxState.Failed,
        };

        long? rowId = null;
        if (state is OutboxState.Sent or OutboxState.Delivered)
        {
            rowId = await this.messageStore.SaveMessageAsync(
                userId: "assistant",
                channelId: request.ChannelId,
                role: "assistant",
                content: request.PersistText ?? request.Text,
                timestamp: this.time.GetUtcNow(),
                messageId: messageId,
                category: request.Category,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (attempt is not null)
        {
            if (state == OutboxState.Ambiguous)
            {
                await this.deliveries!.UnknownAsync(attempt, request.ChannelId, outcome.ErrorClass ?? "unknown", CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await this.deliveries!.AcknowledgedAsync(attempt, request.ChannelId, delivered: rowId is not null, rowId, CancellationToken.None).ConfigureAwait(false);
            }
        }

        return new OutboxResult(null, state, rowId)
        {
            ConversationId = outcome.ConversationId,
            OperationId = attempt?.OperationId,
            AttemptedAt = attempt?.AttemptedAt ?? this.time.GetUtcNow(),
            ErrorClass = outcome.ErrorClass,
            Reason = outcome.Reason,
            Grounding = grounding,
        };
    }
}
