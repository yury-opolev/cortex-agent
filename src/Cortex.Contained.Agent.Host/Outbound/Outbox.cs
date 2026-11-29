using System.Collections.Concurrent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>
/// The durable outbound gateway (spec Part A). Each send writes an <c>Outbox</c> row in the same transaction as its
/// <c>Messages</c> payload, is dispatched inline on the caller's thread under a per-channel lock (a retry never
/// overtakes a newer send to the same channel) and ends in an honest state. <see cref="OutboxSweeper"/> only
/// retries, expires, times out and recovers. Once a row is claimed, bookkeeping ignores the caller's token.
/// </summary>
internal sealed partial class Outbox : IOutbox, IDeliveryReportSink
{
    private const int SweepBatch = 100;
    private const int RecoveryBatch = 500;
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    private readonly IOutboxStore store;
    private readonly IOutboundTransport transport;
    private readonly Func<OutboxOptions> options;
    private readonly TimeProvider time;
    private readonly ILogger<Outbox> logger;
    private readonly DeliveryRecorder? deliveries;
    private readonly OutboundPolicy? policy;
    private readonly OutboundMetrics? metrics;
    private readonly DeliveryGrounding? grounding;
    private readonly PassthroughOutbox passthrough;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> channelLocks = new(StringComparer.Ordinal);
    private readonly DateTimeOffset startedAt;
    private DateTimeOffset lastPrune = DateTimeOffset.MinValue;

    public Outbox(
        IOutboxStore store,
        IMessageStore messageStore,
        IOutboundTransport transport,
        Func<OutboxOptions> options,
        TimeProvider time,
        ILogger<Outbox> logger,
        DeliveryRecorder? deliveries = null,
        OutboundPolicy? policy = null,
        OutboundMetrics? metrics = null,
        DeliveryGrounding? grounding = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(messageStore);
        ArgumentNullException.ThrowIfNull(transport);
        this.store = store;
        this.transport = transport;
        this.options = options;
        this.time = time;
        this.logger = logger;
        this.deliveries = deliveries;
        this.policy = policy;
        this.metrics = metrics;
        this.grounding = grounding;
        this.startedAt = time.GetUtcNow();
        this.passthrough = new PassthroughOutbox(transport, messageStore, time, deliveries, grounding);
    }

    /// <inheritdoc />
    public async Task<OutboxResult> SendAsync(OutboundRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var opts = this.options();
        if (!opts.Enabled)
        {
            return await this.passthrough.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var now = this.time.GetUtcNow();
        var existing = await this.store.GetOutboxByKeyAsync(request.IdempotencyKey, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            this.LogReplayed(existing.Id, request.Kind);
            return ResultFor(existing) with
            {
                Replayed = true,
                Rejection = existing.State == OutboxState.Suppressed ? $"Not sent ({existing.LastErrorClass})." : null,
            };
        }

        var gated = request.Kind.IsPolicyGated();
        var messageId = request.MessageId ?? Guid.NewGuid().ToString("N");

        // Labels are computed now, inside the sending run, and travel with the row so retries record them too.
        var grounding = request.Grounding ?? this.grounding?.Compute(request);
        var row = new OutboxRow
        {
            Id = EventIds.NewOutboxId(),
            IdempotencyKey = request.IdempotencyKey,
            Kind = request.Kind,
            ChannelId = request.ChannelId,
            ConversationId = request.ConversationId,
            CorrelationId = request.CorrelationId,
            RunId = RunScope.Current?.RunId,
            OperationId = EventIds.NewOperationId(),
            ExtraJson = (OutboxExtra.From(request, messageId) with { Grounding = GroundingSpanCodec.Serialize(grounding) }).Serialize(),
            ContentHash = gated ? OutboundContent.Hash(request.ChannelId, request.Text) : null,
            DedupScope = gated ? request.DedupScope ?? OutboundContent.ConversationScope : null,
            State = OutboxState.Pending,
            ExpiresAt = now + opts.ExpiryFor(request.Kind, request.Hints.IsVoice),
            CreatedAt = now,
            UpdatedAt = now,
        };
        if (gated && this.policy is not null)
        {
            var verdict = await this.policy.EvaluateAsync(row, cancellationToken).ConfigureAwait(false);
            if (!verdict.Allowed)
            {
                return await this.SuppressAsync(row, verdict, cancellationToken).ConfigureAwait(false);
            }
        }

        var payload = new MessageRecord
        {
            UserId = "assistant",
            ChannelId = request.ChannelId,
            Role = "assistant",
            Content = request.PersistText ?? request.Text,
            Timestamp = now,
            MessageId = messageId,
            Category = request.Category,
        };

        var inserted = await this.store.InsertOutboxAsync(row, payload, cancellationToken).ConfigureAwait(false);
        if (!inserted.Created)
        {
            this.LogReplayed(inserted.Row.Id, request.Kind);
            return ResultFor(inserted.Row) with { Replayed = true };
        }

        this.metrics?.Enqueued(request.Kind);
        var dispatched = await this.DispatchAsync(inserted.Row, request.Text, request.Hints.ErrorDetail).ConfigureAwait(false);
        return dispatched with { Grounding = grounding };
    }

    /// <summary>Retries due pending rows, expires stale ones and prunes settled rows (one sweeper tick).</summary>
    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var opts = this.options();
        var now = this.time.GetUtcNow();
        foreach (var row in await this.store.ListOutboxByStateAsync(OutboxState.Pending, SweepBatch, cancellationToken).ConfigureAwait(false))
        {
            if (row.ExpiresAt <= now)
            {
                await this.ExpireAsync(row, now).ConfigureAwait(false);
            }
            else if ((row.NextAttemptAt is null || row.NextAttemptAt <= now) && this.transport.IsConnected)
            {
                await this.DispatchAsync(row, text: null, errorDetail: null).ConfigureAwait(false);
            }
        }

        // Reply-like rows the Bridge should have reported on by now: honest "unknown", never resent.
        var reportDeadline = now - TimeSpan.FromSeconds(opts.AckTimeoutSeconds);
        foreach (var row in await this.store.ListOutboxAwaitingReportAsync(reportDeadline, SweepBatch, cancellationToken).ConfigureAwait(false))
        {
            await this.MarkAmbiguousAsync(row, now, "ack_timeout", UnknownReasons.Timeout).ConfigureAwait(false);
            this.FeedBreaker(row.ChannelId, OutboxState.Ambiguous);
        }

        if (now - this.lastPrune >= PruneInterval)
        {
            this.lastPrune = now;
            await this.store.PruneOutboxAsync(now - TimeSpan.FromDays(opts.RetentionDays), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Startup recovery (spec A3): <c>sending</c> rows and <c>sent</c> rows awaiting a report become
    /// <c>ambiguous</c> (we cannot know whether they left); then a normal sweep redispatches or expires pending rows.
    /// </summary>
    public async Task RecoverAsync(CancellationToken cancellationToken)
    {
        var now = this.time.GetUtcNow();
        foreach (var row in await this.store.ListOutboxByStateAsync(OutboxState.Sending, RecoveryBatch, cancellationToken).ConfigureAwait(false))
        {
            if (row.UpdatedAt > this.startedAt)
            {
                // Claimed by this process after it started: still in flight, not orphaned by a restart.
                continue;
            }

            await this.MarkAmbiguousAsync(row, now, UnknownReasons.Restart, UnknownReasons.Restart).ConfigureAwait(false);
        }

        foreach (var row in await this.store.ListOutboxAwaitingReportAsync(this.startedAt, RecoveryBatch, cancellationToken).ConfigureAwait(false))
        {
            await this.MarkAmbiguousAsync(row, now, UnknownReasons.Restart, UnknownReasons.Restart).ConfigureAwait(false);
        }

        await this.SweepAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Settles a row from a Bridge <c>ReportDelivery</c> (spec A3): <c>sending|sent|ambiguous</c> → <c>delivered</c>
    /// or <c>failed</c> (never retried — a reply may have partly streamed). A report that races the inline dispatcher
    /// is retried once against the fresh state.
    /// </summary>
    public async Task ApplyReportAsync(string outboxId, bool ok, Contracts.Hub.DeliveryErrorKind? errorKind, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outboxId);
        for (var pass = 0; pass < 2; pass++)
        {
            var row = await this.store.GetOutboxAsync(outboxId, CancellationToken.None).ConfigureAwait(false);
            if (row is null || row.State is not (OutboxState.Sending or OutboxState.Sent or OutboxState.Ambiguous))
            {
                this.LogReportIgnored(outboxId, ok);
                return;
            }

            var now = this.time.GetUtcNow();
            var to = ok ? OutboxState.Delivered : OutboxState.Failed;
            var transition = new OutboxTransition(row.Id, row.State, to, now)
            {
                AckMode = AckModes.Report,
                LastErrorClass = ok ? null : ErrorClassFor(errorKind),
                MarkMessageUndelivered = !ok,
            };
            if (!await this.store.TransitionOutboxAsync(transition, CancellationToken.None).ConfigureAwait(false))
            {
                continue;
            }

            if (this.Records(row))
            {
                var info = new OutboxEventInfo(row.Id, row.OperationId, row.Kind.ToWire(), Math.Max(1, row.Attempts));
                var interrupted = OutboxExtra.Deserialize(row.ExtraJson).Interrupted;

                // Own key: a legacy-acked row's inline ack would otherwise swallow a late failure report.
                await this.deliveries!.AcknowledgedAsync(new DeliveryAttempt(row.OperationId, now), info, row.ChannelId, ok, row.MessageRowId, AckModes.Report, interrupted, CancellationToken.None, keySuffix: ":report").ConfigureAwait(false);
            }

            this.FeedBreaker(row.ChannelId, to);
            this.metrics?.Terminal(row.Kind, to);
            this.metrics?.AckLatency(row.Kind, now - row.CreatedAt);
            this.LogReported(row.Id, row.Kind, to);
            return;
        }
    }

    private static string ErrorClassFor(Contracts.Hub.DeliveryErrorKind? kind) => kind switch
    {
        Contracts.Hub.DeliveryErrorKind.NotFound => "not_found",
        Contracts.Hub.DeliveryErrorKind.Transient => "transient",
        _ => "rejected",
    };

    private async Task MarkAmbiguousAsync(OutboxRow row, DateTimeOffset now, string errorClass, string reason)
    {
        var transition = new OutboxTransition(row.Id, row.State, OutboxState.Ambiguous, now) { LastErrorClass = errorClass };
        if (!await this.store.TransitionOutboxAsync(transition, CancellationToken.None).ConfigureAwait(false))
        {
            return;
        }

        if (this.Records(row))
        {
            var info = new OutboxEventInfo(row.Id, row.OperationId, row.Kind.ToWire(), row.Attempts);
            await this.deliveries!.UnknownAsync(new DeliveryAttempt(row.OperationId, now), info, row.ChannelId, errorClass, reason, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogAmbiguous(row.Id, row.Kind, row.ChannelId, reason);
    }

    internal async Task<OutboxResult> DispatchAsync(OutboxRow row, string? text, string? errorDetail)
    {
        var gate = this.channelLocks.GetOrAdd(row.ChannelId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            return await this.DispatchLockedAsync(row, text, errorDetail).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<OutboxResult> DispatchLockedAsync(OutboxRow row, string? text, string? errorDetail)
    {
        var now = this.time.GetUtcNow();

        // The caller's row may be a stale snapshot (the sweeper lists, then waits on the channel lock).
        var fresh = await this.store.GetOutboxAsync(row.Id, CancellationToken.None).ConfigureAwait(false);
        if (fresh is null || fresh.State != OutboxState.Pending)
        {
            return ResultFor(fresh ?? row);
        }

        if (fresh.NextAttemptAt is { } notBefore && notBefore > now)
        {
            return ResultFor(fresh);
        }

        row = fresh;
        var extra = OutboxExtra.Deserialize(row.ExtraJson);
        if (row.ExpiresAt <= now)
        {
            return await this.ExpireAsync(row, now).ConfigureAwait(false);
        }

        if (!this.transport.IsConnected)
        {
            // Nothing was attempted, so a half-open probe slot taken by the policy must be released.
            this.policy?.Breaker.RecordNeutral(row.ChannelId);
            return extra.IsVoice ? await this.FailUnsentAsync(row, now).ConfigureAwait(false) : ResultFor(row);
        }

        var attempt = row.Attempts + 1;
        var claim = new OutboxTransition(row.Id, OutboxState.Pending, OutboxState.Sending, now) { Attempts = attempt, ExpectedAttempts = row.Attempts };
        if (!await this.store.TransitionOutboxAsync(claim, CancellationToken.None).ConfigureAwait(false))
        {
            return ResultFor(await this.store.GetOutboxAsync(row.Id, CancellationToken.None).ConfigureAwait(false) ?? row);
        }

        var sending = row with { State = OutboxState.Sending, Attempts = attempt, UpdatedAt = now };
        var info = new OutboxEventInfo(row.Id, row.OperationId, row.Kind.ToWire(), attempt);
        var deliveryAttempt = this.Records(row)
            ? await this.deliveries!.AttemptAsync(info, row.ChannelId, row.Kind.Via(), GroundingSpanCodec.Parse(extra.Grounding), row.MessageRowId, CancellationToken.None).ConfigureAwait(false)
            : new DeliveryAttempt(row.OperationId, now);

        text ??= extra.SendText;
        if (text is null && row.MessageRowId is { } messageRowId)
        {
            text = await this.store.GetOutboxPayloadTextAsync(messageRowId, CancellationToken.None).ConfigureAwait(false);
        }

        var outcome = text is null
            ? new TransportOutcome(TransportResult.Rejected) { ErrorClass = "payload_missing" }
            : await this.transport.SendAsync(
                new OutboxEnvelope(row.Id, row.Kind, row.ChannelId, row.ConversationId, row.CorrelationId, text, extra) { ErrorDetail = errorDetail },
                CancellationToken.None).ConfigureAwait(false);

        return await this.ApplyOutcomeAsync(sending, info, deliveryAttempt, extra, outcome).ConfigureAwait(false);
    }

    private async Task<OutboxResult> ApplyOutcomeAsync(OutboxRow row, OutboxEventInfo info, DeliveryAttempt attempt, OutboxExtra extra, TransportOutcome outcome)
    {
        var opts = this.options();
        var now = this.time.GetUtcNow();
        var transition = outcome.Result switch
        {
            TransportResult.Delivered => new OutboxTransition(row.Id, OutboxState.Sending, OutboxState.Delivered, now) { AckMode = AckModes.ClientResult },
            TransportResult.Sent => new OutboxTransition(row.Id, OutboxState.Sending, OutboxState.Sent, now)
            {
                AckMode = row.Kind.IsReportAcknowledged() && this.transport.SupportsDeliveryReports ? AckModes.Report : AckModes.Legacy,
            },
            TransportResult.NotConnected or TransportResult.Transient when !extra.IsVoice && row.Attempts < opts.MaxAttempts =>
                new OutboxTransition(row.Id, OutboxState.Sending, OutboxState.Pending, now)
                {
                    NextAttemptAt = now + opts.BackoffFor(row.Attempts),
                    LastErrorClass = outcome.ErrorClass,
                },
            TransportResult.Ambiguous => new OutboxTransition(row.Id, OutboxState.Sending, OutboxState.Ambiguous, now) { LastErrorClass = outcome.ErrorClass },
            _ => new OutboxTransition(row.Id, OutboxState.Sending, OutboxState.Failed, now)
            {
                LastErrorClass = outcome.ErrorClass,
                AckMode = AckModes.ClientResult,
                MarkMessageUndelivered = true,
            },
        };

        if (!await this.store.TransitionOutboxAsync(transition, CancellationToken.None).ConfigureAwait(false))
        {
            // A Bridge report raced the inline bookkeeping and already settled the row.
            return ResultFor(await this.store.GetOutboxAsync(row.Id, CancellationToken.None).ConfigureAwait(false) ?? row, outcome);
        }

        await this.RecordOutcomeAsync(row, info, attempt, transition, outcome, extra).ConfigureAwait(false);
        this.FeedBreaker(row.ChannelId, transition.To);
        if (transition.To == OutboxState.Pending)
        {
            this.metrics?.Retried(row.Kind);
        }
        else if (transition.To != OutboxState.Sent || !string.Equals(transition.AckMode, AckModes.Report, StringComparison.Ordinal))
        {
            this.metrics?.Terminal(row.Kind, transition.To);
            this.metrics?.AckLatency(row.Kind, now - row.CreatedAt);
        }
        this.LogDispatched(row.Id, row.Kind, row.ChannelId, transition.To, outcome.ErrorClass);
        var settled = row with
        {
            State = transition.To,
            UpdatedAt = now,
            NextAttemptAt = transition.NextAttemptAt,
            AckMode = transition.AckMode ?? row.AckMode,
            LastErrorClass = transition.LastErrorClass ?? row.LastErrorClass,
        };
        return ResultFor(settled, outcome);
    }

    private async Task RecordOutcomeAsync(OutboxRow row, OutboxEventInfo info, DeliveryAttempt attempt, OutboxTransition transition, TransportOutcome outcome, OutboxExtra extra)
    {
        if (!this.Records(row))
        {
            return;
        }

        switch (transition.To)
        {
            case OutboxState.Delivered:
            case OutboxState.Sent when string.Equals(transition.AckMode, AckModes.Legacy, StringComparison.Ordinal):
                await this.deliveries!.AcknowledgedAsync(attempt, info, row.ChannelId, delivered: true, row.MessageRowId, transition.AckMode!, extra.Interrupted, CancellationToken.None).ConfigureAwait(false);
                break;
            case OutboxState.Failed:
            case OutboxState.Pending when outcome.Result == TransportResult.Transient:
                await this.deliveries!.AcknowledgedAsync(attempt, info, row.ChannelId, delivered: false, row.MessageRowId, AckModes.ClientResult, interrupted: false, CancellationToken.None).ConfigureAwait(false);
                break;
            case OutboxState.Ambiguous:
                var reason = string.Equals(outcome.ErrorClass, nameof(TimeoutException), StringComparison.Ordinal) ? UnknownReasons.Timeout : UnknownReasons.Exception;
                await this.deliveries!.UnknownAsync(attempt, info, row.ChannelId, outcome.ErrorClass ?? "unknown", reason, CancellationToken.None).ConfigureAwait(false);
                break;
        }
    }

    private async Task<OutboxResult> ExpireAsync(OutboxRow row, DateTimeOffset now)
    {
        var expire = new OutboxTransition(row.Id, OutboxState.Pending, OutboxState.Failed, now)
        {
            LastErrorClass = SuppressReasons.Expired,
            MarkMessageUndelivered = true,
        };
        if (!await this.store.TransitionOutboxAsync(expire, CancellationToken.None).ConfigureAwait(false))
        {
            return ResultFor(await this.store.GetOutboxAsync(row.Id, CancellationToken.None).ConfigureAwait(false) ?? row);
        }

        if (this.Records(row))
        {
            await this.deliveries!.SuppressedAsync(new OutboxEventInfo(row.Id, row.OperationId, row.Kind.ToWire(), row.Attempts), row.ChannelId, SuppressReasons.Expired, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogExpired(row.Id, row.Kind, row.ChannelId);
        this.metrics?.Suppressed(SuppressReasons.Expired);
        this.metrics?.Terminal(row.Kind, OutboxState.Failed);
        this.policy?.Breaker.RecordNeutral(row.ChannelId);
        return ResultFor(row with { State = OutboxState.Failed, UpdatedAt = now, LastErrorClass = SuppressReasons.Expired });
    }

    private async Task<OutboxResult> FailUnsentAsync(OutboxRow row, DateTimeOffset now)
    {
        var fail = new OutboxTransition(row.Id, OutboxState.Pending, OutboxState.Failed, now) { LastErrorClass = "not_connected", MarkMessageUndelivered = true };
        await this.store.TransitionOutboxAsync(fail, CancellationToken.None).ConfigureAwait(false);
        this.LogDispatched(row.Id, row.Kind, row.ChannelId, OutboxState.Failed, "not_connected");
        this.metrics?.Terminal(row.Kind, OutboxState.Failed);
        this.policy?.Breaker.RecordNeutral(row.ChannelId);
        return ResultFor(row with { State = OutboxState.Failed, UpdatedAt = now, LastErrorClass = "not_connected" });
    }

    private async Task<OutboxResult> SuppressAsync(OutboxRow row, PolicyVerdict verdict, CancellationToken cancellationToken)
    {
        // Suppressed rows carry no payload: nothing was sent and nothing should appear in the chat UI.
        var inserted = await this.store.InsertOutboxAsync(row with { State = OutboxState.Suppressed, LastErrorClass = verdict.Reason }, payload: null, cancellationToken).ConfigureAwait(false);
        if (!inserted.Created)
        {
            return ResultFor(inserted.Row) with { Replayed = true };
        }

        if (this.Records(row))
        {
            await this.deliveries!.SuppressedAsync(new OutboxEventInfo(row.Id, row.OperationId, row.Kind.ToWire(), 0), row.ChannelId, verdict.Reason!, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogSuppressed(row.Id, row.Kind, row.ChannelId, verdict.Reason!);
        this.metrics?.Suppressed(verdict.Reason!);
        return ResultFor(inserted.Row) with { Rejection = verdict.Message };
    }

    private void FeedBreaker(string channelId, OutboxState state)
    {
        if (this.policy is null)
        {
            return;
        }

        switch (state)
        {
            case OutboxState.Sent or OutboxState.Delivered:
                this.policy.Breaker.RecordSuccess(channelId);
                break;
            case OutboxState.Failed or OutboxState.Ambiguous:
                this.policy.Breaker.RecordFailure(channelId);
                break;
            default:
                this.policy.Breaker.RecordNeutral(channelId);
                break;
        }
    }

    private bool Records(OutboxRow row) => this.deliveries is not null && row.Kind != OutboundKind.TaskRecord;

    private static OutboxResult ResultFor(OutboxRow row, TransportOutcome? outcome = null) => new(row.Id, row.State, row.MessageRowId)
    {
        OperationId = row.OperationId,
        AttemptedAt = row.UpdatedAt,
        ExpiresAt = row.ExpiresAt,
        ConversationId = outcome?.ConversationId,
        ErrorClass = outcome?.ErrorClass ?? row.LastErrorClass,
        Reason = outcome?.Reason,
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "outbox {OutboxId} ({Kind}) reported by the Bridge: {State}")]
    private partial void LogReported(string outboxId, OutboundKind kind, OutboxState state);

    [LoggerMessage(Level = LogLevel.Debug, Message = "outbox report for {OutboxId} ignored (ok={Ok}): unknown or settled row")]
    private partial void LogReportIgnored(string outboxId, bool ok);
    [LoggerMessage(Level = LogLevel.Information, Message = "outbox {OutboxId} ({Kind}) to {ChannelId} suppressed: {Reason}")]
    private partial void LogSuppressed(string outboxId, OutboundKind kind, string channelId, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "outbox {OutboxId} ({Kind}) replayed: idempotency key already used")]
    private partial void LogReplayed(string outboxId, OutboundKind kind);

    [LoggerMessage(Level = LogLevel.Information, Message = "outbox {OutboxId} ({Kind}) to {ChannelId}: {State} errorClass={ErrorClass}")]
    private partial void LogDispatched(string outboxId, OutboundKind kind, string channelId, OutboxState state, string? errorClass);

    [LoggerMessage(Level = LogLevel.Warning, Message = "outbox {OutboxId} ({Kind}) to {ChannelId} expired unsent")]
    private partial void LogExpired(string outboxId, OutboundKind kind, string channelId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "outbox {OutboxId} ({Kind}) to {ChannelId} is ambiguous ({Reason})")]
    private partial void LogAmbiguous(string outboxId, OutboundKind kind, string channelId, string reason);
}
