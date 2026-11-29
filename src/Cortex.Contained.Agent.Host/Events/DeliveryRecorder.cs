using Cortex.Contained.Agent.Host.Storage;
using System.Text.Json.Nodes;

namespace Cortex.Contained.Agent.Host.Events;

/// <summary>One send operation in progress.</summary>
/// <param name="OperationId">The operation ID (<c>op_…</c>) shared by all of its events.</param>
/// <param name="AttemptedAt">When the send was attempted.</param>
public sealed record DeliveryAttempt(string OperationId, DateTimeOffset AttemptedAt);

/// <summary>Outbox identity carried by the delivery events of one dispatch attempt (spec A5).</summary>
/// <param name="OutboxId">Row id (<c>ob_…</c>).</param>
/// <param name="OperationId">The row's operation id, shared by all its attempts.</param>
/// <param name="Kind">Wire kind.</param>
/// <param name="Attempt">1-based attempt number (0 for events without an attempt, e.g. suppression).</param>
public sealed record OutboxEventInfo(string OutboxId, string OperationId, string Kind, int Attempt);

/// <summary>
/// Records sends as attempted → acknowledged | unknown (§4.1). The attempt links the delivery to
/// its run and to the run's <c>tool_result</c> evidence so far (delivery → run → call → result).
/// Best effort: a failed append is logged and never blocks the send.
/// </summary>
public sealed partial class DeliveryRecorder
{
    /// <summary>Most evidence IDs linked from one attempt (newest kept).</summary>
    internal const int MaxEvidence = 50;

    private const int MaxProducerChars = 200;

    private readonly IEventLog log;
    private readonly TimeProvider time;
    private readonly ILogger<DeliveryRecorder> logger;
    private readonly IStorageState? storage;

    public DeliveryRecorder(IEventLog log, TimeProvider time, ILogger<DeliveryRecorder> logger, IStorageState? storage = null)
    {
        this.log = log;
        this.time = time;
        this.logger = logger;
        this.storage = storage;
    }

    /// <summary>Records <c>delivery_attempted</c> to <paramref name="channelId"/>; call before the send.</summary>
    /// <param name="channelId">The target channel.</param>
    /// <param name="via"><c>proactive</c> (send_message, transfer greeting) or <c>reply</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task<DeliveryAttempt> AttemptAsync(string channelId, string via, CancellationToken cancellationToken)
        => this.AttemptCoreAsync(EventIds.NewOperationId(), channelId, via, outbox: null, grounding: null, messageRowId: null, cancellationToken);

    /// <summary>Records <c>delivery_attempted</c> with the send's grounding labels (passthrough mode; no message row yet).</summary>
    public Task<DeliveryAttempt> AttemptAsync(string channelId, string via, JsonObject? grounding, CancellationToken cancellationToken)
        => this.AttemptCoreAsync(EventIds.NewOperationId(), channelId, via, outbox: null, grounding, messageRowId: null, cancellationToken);

    /// <summary>Records <c>delivery_attempted</c> for outbox attempt <paramref name="outbox"/> (reuses the row's operation id).</summary>
    public Task<DeliveryAttempt> AttemptAsync(OutboxEventInfo outbox, string channelId, string via, CancellationToken cancellationToken)
        => this.AttemptAsync(outbox, channelId, via, grounding: null, messageRowId: null, cancellationToken);

    /// <summary>
    /// Records <c>delivery_attempted</c> for outbox attempt <paramref name="outbox"/> with the send's grounding labels
    /// (<see cref="Grounding.GroundingSpanCodec"/> payload) and, with them, the payload row they resolve against.
    /// </summary>
    public Task<DeliveryAttempt> AttemptAsync(OutboxEventInfo outbox, string channelId, string via, JsonObject? grounding, long? messageRowId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        return this.AttemptCoreAsync(outbox.OperationId, channelId, via, outbox, grounding, messageRowId, cancellationToken);
    }

    /// <summary>Records <c>delivery_acknowledged</c> for an outbox attempt.</summary>
    public Task AcknowledgedAsync(DeliveryAttempt attempt, OutboxEventInfo outbox, string channelId, bool delivered, long? messageRowId, string ackMode, bool interrupted, CancellationToken cancellationToken, string keySuffix = "")
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(outbox);
        var payload = new JsonObject { ["delivered"] = delivered, ["outboxId"] = outbox.OutboxId, ["ackMode"] = ackMode };
        if (messageRowId is { } rowId)
        {
            payload["messageRowId"] = rowId;
        }

        if (interrupted)
        {
            payload["interrupted"] = true;
        }

        return this.AppendTerminalAsync(attempt, channelId, EventTypes.DeliveryAcknowledged, payload, cancellationToken, Key(outbox, EventTypes.DeliveryAcknowledged) + keySuffix);
    }

    /// <summary>Records <c>delivery_unknown</c> for an outbox attempt; <paramref name="reason"/> is a <see cref="Outbound.UnknownReasons"/> value.</summary>
    public Task UnknownAsync(DeliveryAttempt attempt, OutboxEventInfo outbox, string channelId, string errorClass, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(outbox);
        var payload = new JsonObject { ["errorClass"] = errorClass, ["outboxId"] = outbox.OutboxId, ["reason"] = reason };
        return this.AppendTerminalAsync(attempt, channelId, EventTypes.DeliveryUnknown, payload, cancellationToken, Key(outbox, EventTypes.DeliveryUnknown));
    }

    /// <summary>Records <c>delivery_suppressed</c>; <paramref name="reason"/> is a <see cref="Outbound.SuppressReasons"/> value.</summary>
    public Task SuppressedAsync(OutboxEventInfo outbox, string channelId, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        var payload = new JsonObject { ["outboxId"] = outbox.OutboxId, ["kind"] = outbox.Kind, ["reason"] = reason };
        return this.AppendTerminalAsync(new DeliveryAttempt(outbox.OperationId, this.time.GetUtcNow()), channelId, EventTypes.DeliverySuppressed, payload, cancellationToken, Key(outbox, EventTypes.DeliverySuppressed));
    }

    private static string Key(OutboxEventInfo outbox, string type) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{outbox.OutboxId}:{type}:{outbox.Attempt}");

    private async Task<DeliveryAttempt> AttemptCoreAsync(string operationId, string channelId, string via, OutboxEventInfo? outbox, JsonObject? grounding, long? messageRowId, CancellationToken cancellationToken)
    {
        var attempt = new DeliveryAttempt(operationId, this.time.GetUtcNow());
        if (this.StorageNotReady(EventTypes.DeliveryAttempted, attempt.OperationId))
        {
            return attempt;
        }

        var run = RunScope.Current;
        try
        {
            var evidence = run is null
                ? []
                : (await this.log.ListRunAsync(run.RunId, cancellationToken).ConfigureAwait(false))
                    .Where(e => e.Type == EventTypes.ToolResult)
                    .Select(e => e.Id)
                    .TakeLast(MaxEvidence)
                    .ToList();
            var payload = new JsonObject
            {
                ["channel"] = channelId,
                ["via"] = via,
                ["evidence"] = new JsonArray([.. evidence.Select(id => (JsonNode?)JsonValue.Create(id))]),
            };
            if (run?.Label is { } label)
            {
                payload["producer"] = label.Length > MaxProducerChars ? label[..MaxProducerChars] : label;
            }

            if (outbox is not null)
            {
                payload["outboxId"] = outbox.OutboxId;
                payload["kind"] = outbox.Kind;
                payload["attempt"] = outbox.Attempt;
            }

            // Content-free labels (offsets, kinds, statuses, evidence ids); the row id lets event_get resolve them.
            if (grounding is not null)
            {
                payload["grounding"] = grounding.DeepClone();
                if (messageRowId is { } rowId)
                {
                    payload["messageRowId"] = rowId;
                }
            }

            await this.log.AppendAsync(
                EventDraft.ForRun(EventTypes.DeliveryAttempted, run) with
                {
                    ChannelId = channelId,
                    OperationId = attempt.OperationId,
                    IdempotencyKey = outbox is null ? attempt.OperationId + ":attempted" : Key(outbox, EventTypes.DeliveryAttempted),
                    Ts = attempt.AttemptedAt,
                    Payload = payload,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.LogRecordFailed(EventTypes.DeliveryAttempted, attempt.OperationId, ex.Message);
        }

        return attempt;
    }

    /// <summary>Records <c>delivery_acknowledged</c>: the Bridge answered; <paramref name="delivered"/> says how.</summary>
    public Task AcknowledgedAsync(DeliveryAttempt attempt, string channelId, bool delivered, long? messageRowId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        var payload = new JsonObject { ["delivered"] = delivered };
        if (messageRowId is { } rowId)
        {
            payload["messageRowId"] = rowId;
        }

        return this.AppendTerminalAsync(attempt, channelId, EventTypes.DeliveryAcknowledged, payload, cancellationToken);
    }

    /// <summary>Records <c>delivery_unknown</c>: the send failed in transport, so arrival is unknown.</summary>
    public Task UnknownAsync(DeliveryAttempt attempt, string channelId, string errorClass, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        return this.AppendTerminalAsync(attempt, channelId, EventTypes.DeliveryUnknown, new JsonObject { ["errorClass"] = errorClass }, cancellationToken);
    }

    private async Task AppendTerminalAsync(DeliveryAttempt attempt, string channelId, string type, JsonObject payload, CancellationToken cancellationToken, string? idempotencyKey = null)
    {
        if (this.StorageNotReady(type, attempt.OperationId))
        {
            return;
        }

        try
        {
            await this.log.AppendAsync(
                EventDraft.ForRun(type, RunScope.Current) with
                {
                    ChannelId = channelId,
                    OperationId = attempt.OperationId,
                    IdempotencyKey = idempotencyKey ?? attempt.OperationId + ":" + type,
                    Ts = this.time.GetUtcNow(),
                    Payload = payload,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.LogRecordFailed(type, attempt.OperationId, ex.Message);
        }
    }

    // Best effort: a send never waits for a storage key that has not arrived.
    private bool StorageNotReady(string eventType, string operationId)
    {
        if (this.storage is not { CanServeWithoutWaiting: false })
        {
            return false;
        }

        this.LogRecordSkipped(eventType, operationId);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Skipped recording {EventType} for send {OperationId}: storage is not open")]
    private partial void LogRecordSkipped(string eventType, string operationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not record {EventType} for send {OperationId}: {Error}")]
    private partial void LogRecordFailed(string eventType, string operationId, string error);
}
