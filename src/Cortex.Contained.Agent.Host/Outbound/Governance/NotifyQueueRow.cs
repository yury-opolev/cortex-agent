using System.Text.Json;
using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>One <c>NotifyQueue</c> row: a governed send waiting for its digest. Its text lives in <c>Messages</c>.</summary>
public sealed record NotifyQueueRow
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary><c>nq_…</c>.</summary>
    public required string Id { get; init; }

    /// <summary>The producer's idempotency key (a replayed tool call queues once).</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>Payload row (category <c>Deferred</c> while queued).</summary>
    public long MessageRowId { get; init; }

    /// <summary>Wire kind of the original send.</summary>
    public required string Kind { get; init; }

    /// <summary>Channel the producer targeted.</summary>
    public required string ChannelId { get; init; }

    /// <summary>See <see cref="NotifyProducer.Key"/>.</summary>
    public required string ProducerKey { get; init; }

    /// <summary>See <see cref="NotifyProducer.Kind"/>.</summary>
    public required string ProducerKind { get; init; }

    /// <summary>See <see cref="NotifyProducer.Label"/>.</summary>
    public string? ProducerLabel { get; init; }

    /// <summary>Producing run.</summary>
    public string? RunId { get; init; }

    /// <summary>A <see cref="NotifyReasons"/> queue reason.</summary>
    public required string Reason { get; init; }

    /// <summary>Digest time.</summary>
    public required DateTimeOffset ReleaseAt { get; init; }

    /// <summary>Dropped (never digested) after this.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>A <see cref="NotifyQueueStates"/> value.</summary>
    public required string State { get; init; }

    /// <summary>Serialized images (cleared when the row settles).</summary>
    public string? AttachmentsJson { get; init; }

    /// <summary>Grounding labels of the item's text (<c>GroundingSpanCodec</c> JSON; content-free), or null.</summary>
    public string? GroundingJson { get; init; }

    /// <summary>The digest outbox row that delivered it.</summary>
    public string? DigestOutboxId { get; init; }

    /// <summary>Queue time.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Last state change.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>JSON for <see cref="AttachmentsJson"/> (null when there are none).</summary>
    public static string? SerializeAttachments(IReadOnlyList<MediaAttachment>? attachments) =>
        attachments is { Count: > 0 } ? JsonSerializer.Serialize(attachments, Json) : null;

    /// <summary>Reads <see cref="AttachmentsJson"/>.</summary>
    public static IReadOnlyList<MediaAttachment>? DeserializeAttachments(string? json) =>
        string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<List<MediaAttachment>>(json, Json);
}

/// <summary><c>NotifyQueue.State</c> values.</summary>
public static class NotifyQueueStates
{
    /// <summary>Waiting for its digest.</summary>
    public const string Queued = "queued";

    /// <summary>Delivered inside a digest.</summary>
    public const string Digested = "digested";

    /// <summary>Dropped: older than its expiry.</summary>
    public const string Expired = "expired";

    /// <summary>Dropped: a mute rule created after it was queued matches it.</summary>
    public const string Suppressed = "suppressed";
}

/// <summary>Result of <see cref="INotifyQueueStore.EnqueueNotificationAsync"/>.</summary>
/// <param name="Row">The stored row (the existing one when the key was taken).</param>
/// <param name="Created">False when the idempotency key already existed (nothing written).</param>
public sealed record NotifyQueueInsertResult(NotifyQueueRow Row, bool Created);

/// <summary>Result of <see cref="INotifyQueueStore.RequeueDigestedNotificationsAsync"/>.</summary>
/// <param name="Requeued">Items put back in the queue.</param>
/// <param name="Expired">Items already past their expiry (dropped).</param>
public sealed record NotifyRequeueResult(int Requeued, int Expired);

/// <summary>Budget counts derived from <c>Outbox</c> rows.</summary>
/// <param name="SentToday">Since owner-local midnight.</param>
/// <param name="SentLastMinute">In the last 60 seconds.</param>
/// <param name="UrgentToday">Urgent ones since owner-local midnight.</param>
public sealed record NotifyBudgetCounts(int SentToday, int SentLastMinute, int UrgentToday);
