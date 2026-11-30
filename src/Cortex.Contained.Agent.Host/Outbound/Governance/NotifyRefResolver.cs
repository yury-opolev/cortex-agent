using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>
/// Resolves the delivery the owner means ("this") to the producer a mute applies to (spec §2.9): an attempt event
/// (<c>ev_…</c>, shown by the deliveries projection), a send operation (<c>op_…</c>), an outbox row (<c>ob_…</c>) or a
/// queued item (<c>nq_…</c>). The model names the delivery; the key is derived from recorded provenance.
/// </summary>
public sealed class NotifyRefResolver
{
    private const string TaskKeyPrefix = "task:";

    private readonly IEventLog events;
    private readonly IOutboxStore outbox;
    private readonly INotifyQueueStore queue;

    /// <summary>Creates the resolver.</summary>
    public NotifyRefResolver(IEventLog events, IOutboxStore outbox, INotifyQueueStore queue)
    {
        this.events = events;
        this.outbox = outbox;
        this.queue = queue;
    }

    /// <summary>The producer behind <paramref name="reference"/>, or null when it is unknown.</summary>
    public async Task<NotifyProducer?> ResolveAsync(string reference, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var id = reference.Trim();
        if (id.StartsWith(EventIds.QueuePrefix, StringComparison.Ordinal))
        {
            var row = await this.queue.GetNotificationAsync(id, cancellationToken).ConfigureAwait(false);
            return row is null ? null : new NotifyProducer(row.ProducerKey, row.ProducerKind, TaskIdOf(row.ProducerKey), row.ProducerLabel);
        }

        if (id.StartsWith(EventIds.OutboxPrefix, StringComparison.Ordinal))
        {
            var row = await this.outbox.GetOutboxAsync(id, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                return null;
            }

            return row.Kind == OutboundKind.Followup
                ? NotifyProducer.For(null, null, null, OutboundKind.Followup, NotifyProducer.FollowupSource(row.IdempotencyKey))
                : await this.FromOperationAsync(row.OperationId, cancellationToken).ConfigureAwait(false);
        }

        if (id.StartsWith(EventIds.OperationPrefix, StringComparison.Ordinal))
        {
            return await this.FromOperationAsync(id, cancellationToken).ConfigureAwait(false);
        }

        if (!EventIds.IsEventId(id))
        {
            return null;
        }

        var record = await this.events.GetAsync(id, cancellationToken).ConfigureAwait(false);
        return record is { Type: EventTypes.DeliveryAttempted } ? await this.FromAttemptAsync(record, cancellationToken).ConfigureAwait(false) : null;
    }

    private static string? TaskIdOf(string producerKey) =>
        producerKey.StartsWith(TaskKeyPrefix, StringComparison.Ordinal) ? producerKey[TaskKeyPrefix.Length..] : null;

    private async Task<NotifyProducer?> FromOperationAsync(string operationId, CancellationToken cancellationToken)
    {
        var records = await this.events.ListOperationAsync(operationId, cancellationToken).ConfigureAwait(false);
        var attempt = records.FirstOrDefault(record => string.Equals(record.Type, EventTypes.DeliveryAttempted, StringComparison.Ordinal));
        return attempt is null ? null : await this.FromAttemptAsync(attempt, cancellationToken).ConfigureAwait(false);
    }

    private async Task<NotifyProducer> FromAttemptAsync(EventRecord attempt, CancellationToken cancellationToken)
    {
        if (string.Equals((string?)attempt.Payload["kind"], OutboundKind.Followup.ToWire(), StringComparison.Ordinal)
            && (string?)attempt.Payload["outboxId"] is { } outboxId
            && await this.outbox.GetOutboxAsync(outboxId, cancellationToken).ConfigureAwait(false) is { } row)
        {
            return NotifyProducer.For(null, null, null, OutboundKind.Followup, NotifyProducer.FollowupSource(row.IdempotencyKey));
        }

        return NotifyProducer.For(attempt.AuthorKind, attempt.AuthorId, (string?)attempt.Payload["producer"], OutboundKind.Proactive, null);
    }
}
