using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Events;

/// <summary>One <c>reply_outcome</c> (spec B4). Never carries text: ids, enums and counts only.</summary>
/// <param name="CorrelationId">The directed message (idempotency: one event per correlation id).</param>
/// <param name="ChannelId">Its channel.</param>
/// <param name="Outcome">A <see cref="ReplyOutcomes"/> value.</param>
public sealed record ReplyOutcomeEvent(string CorrelationId, string ChannelId, string Outcome)
{
    /// <summary><c>no_reply</c> reason enum value.</summary>
    public string? Reason { get; init; }

    /// <summary>The nudge was used.</summary>
    public bool Nudged { get; init; }

    /// <summary>LLM calls of the turn.</summary>
    public int Rounds { get; init; }

    /// <summary>Outbox row of the reply/notice, if any.</summary>
    public string? OutboxId { get; init; }

    /// <summary>That row's state when the turn ended.</summary>
    public string? Delivery { get; init; }

    /// <summary>For <c>merged</c>: the correlation id whose turn answered it.</summary>
    public string? Into { get; init; }

    /// <summary>Stored row of the directed message (for the causation link); 0 when none.</summary>
    public long UserMessageRowId { get; init; }
}

/// <summary>Records <c>reply_outcome</c> events and the reply metrics. Best effort: a failed append is logged.</summary>
public sealed partial class ReplyOutcomeRecorder
{
    private readonly IEventLog log;
    private readonly TimeProvider time;
    private readonly ILogger<ReplyOutcomeRecorder> logger;
    private readonly IStorageState? storage;
    private readonly OutboundMetrics? metrics;

    /// <summary>Creates the recorder.</summary>
    public ReplyOutcomeRecorder(IEventLog log, TimeProvider time, ILogger<ReplyOutcomeRecorder> logger, IStorageState? storage = null, OutboundMetrics? metrics = null)
    {
        this.log = log;
        this.time = time;
        this.logger = logger;
        this.storage = storage;
        this.metrics = metrics;
    }

    /// <summary>Appends <paramref name="outcome"/> (a repeat for the same correlation id is ignored by the event log).</summary>
    /// <param name="outcome">The outcome.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task RecordAsync(ReplyOutcomeEvent outcome, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (!string.Equals(outcome.Outcome, ReplyOutcomes.Merged, StringComparison.Ordinal))
        {
            this.metrics?.ReplyOutcome(outcome.Outcome, outcome.Nudged);
        }

        if (this.storage is { CanServeWithoutWaiting: false })
        {
            this.LogRecordSkipped(outcome.Outcome);
            return;
        }

        try
        {
            var causation = outcome.UserMessageRowId > 0
                ? await this.log.FindMessageEventIdAsync(outcome.UserMessageRowId, cancellationToken).ConfigureAwait(false)
                : null;
            var payload = new JsonObject { ["outcome"] = outcome.Outcome, ["nudged"] = outcome.Nudged, ["rounds"] = outcome.Rounds };
            if (outcome.Reason is { } reason)
            {
                payload["reason"] = reason;
            }

            if (outcome.OutboxId is { } outboxId)
            {
                payload["outboxId"] = outboxId;
            }

            if (outcome.Delivery is { } delivery)
            {
                payload["delivery"] = delivery;
            }

            if (outcome.Into is { } into)
            {
                payload["into"] = into;
            }

            await this.log.AppendAsync(
                EventDraft.ForRun(EventTypes.ReplyOutcome, RunScope.Current) with
                {
                    ChannelId = outcome.ChannelId,
                    CausationId = causation,
                    IdempotencyKey = "reply_outcome:" + outcome.CorrelationId,
                    Ts = this.time.GetUtcNow(),
                    Payload = payload,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.LogRecordFailed(outcome.Outcome, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Skipped recording reply_outcome {Outcome}: storage is not open")]
    private partial void LogRecordSkipped(string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not record reply_outcome {Outcome}: {Error}")]
    private partial void LogRecordFailed(string outcome, string error);
}
