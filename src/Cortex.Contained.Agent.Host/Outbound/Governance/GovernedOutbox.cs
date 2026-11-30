using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>
/// Proactivity governance in front of the outbox (spec §2.2). Governed kinds (proactive, follow-up; never voice) are
/// decided by <see cref="NotifyGovernor"/> before dedup and caps: a send that passes is handed to the inner outbox
/// unchanged (plus the urgent flag); a queued send writes a <c>NotifyQueue</c> row and a <c>Deferred</c> message and
/// never an <c>Outbox</c> row; a suppressed send writes nothing but an event. Budgets are counted from outbox rows.
/// </summary>
public sealed partial class GovernedOutbox : IOutbox, IDisposable
{
    /// <summary><see cref="OutboxResult.Governance"/> of a queued send.</summary>
    internal const string QueuedOutcome = "queued";

    private readonly IOutbox inner;
    private readonly IOutboxStore outboxStore;
    private readonly INotifyQueueStore queue;
    private readonly Func<NotifySettings> settings;
    private readonly Func<bool> outboxEnabled;
    private readonly TimeProvider time;
    private readonly TimeZoneInfo zone;
    private readonly Func<string, bool> isUrgentTask;
    private readonly ILogger<GovernedOutbox> logger;
    private readonly NotifyEventRecorder? events;
    private readonly IMuteRuleStore? mutes;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly NotifyMetrics? metrics;
    private readonly DeliveryGrounding? grounding;

    /// <summary>Creates the decorator over <paramref name="inner"/> (the durable outbox).</summary>
    public GovernedOutbox(
        IOutbox inner,
        IOutboxStore outboxStore,
        INotifyQueueStore queue,
        Func<NotifySettings> settings,
        Func<bool> outboxEnabled,
        TimeProvider time,
        TimeZoneInfo zone,
        Func<string, bool> isUrgentTask,
        ILogger<GovernedOutbox> logger,
        NotifyEventRecorder? events = null,
        IMuteRuleStore? mutes = null,
        NotifyMetrics? metrics = null,
        DeliveryGrounding? grounding = null)
    {
        this.inner = inner;
        this.outboxStore = outboxStore;
        this.queue = queue;
        this.settings = settings;
        this.outboxEnabled = outboxEnabled;
        this.time = time;
        this.zone = zone;
        this.isUrgentTask = isUrgentTask;
        this.logger = logger;
        this.events = events;
        this.mutes = mutes;
        this.metrics = metrics;
        this.grounding = grounding;
    }

    /// <inheritdoc />
    public async Task<OutboxResult> SendAsync(OutboundRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var current = this.settings();
        if (!request.Kind.IsGoverned() || request.Hints.IsVoice || !current.Enabled || !this.outboxEnabled()
            || await this.outboxStore.GetOutboxByKeyAsync(request.IdempotencyKey, cancellationToken).ConfigureAwait(false) is not null)
        {
            // Not governed, or already decided and sent once (the outbox replays its row).
            return await this.inner.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        // One decision at a time: the budget is counted from outbox rows, so the count, the decision and the insert
        // (or queue record) must not interleave with another send's.
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await this.GovernAsync(request, current, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this.gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => this.gate.Dispose();

    private async Task<OutboxResult> GovernAsync(OutboundRequest request, NotifySettings current, CancellationToken cancellationToken)
    {
        var now = this.time.GetUtcNow();
        if (await this.queue.GetNotificationByKeyAsync(request.IdempotencyKey, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return QueuedResult(existing, existing.Id + " was already queued; do not resend.", replayed: true, now);
        }

        var run = RunScope.Current;
        var producer = NotifyProducer.For(run, request.Kind, NotifyProducer.FollowupSource(request.IdempotencyKey));
        var (urgent, urgentReason) = this.Urgency(request, run);
        var counts = await this.queue.CountNotifyBudgetAsync(ActiveHours.DayStart(now, this.zone), now.AddSeconds(-60), cancellationToken).ConfigureAwait(false);
        var activeMutes = await this.LoadMutesAsync(now, cancellationToken).ConfigureAwait(false);

        // A session timer is something the owner asked for: it bypasses caps and quiet hours, but mutes still apply.
        var timer = run is { AuthorKind: AuthorKinds.Timer };
        var decision = NotifyGovernor.Decide(
            new NotifyRequest(request.Kind.ToWire(), request.ChannelId, request.Text, producer.Key, producer.TaskId, urgent, urgentReason, request.NotifyExpiresAfter is { } after ? now + after : null, request.OwnerRequested || timer, MutesApply: timer && !request.OwnerRequested),
            new NotifyContext(now, this.zone, current, counts.SentToday, counts.SentLastMinute, counts.UrgentToday, activeMutes));

        switch (decision)
        {
            case QueueForDigest queued:
                return await this.QueueAsync(request, producer, run, queued, current, now, cancellationToken).ConfigureAwait(false);
            case RejectNotification rejected:
                return this.Reject(request, rejected, current, counts, now);
            case SuppressNotification suppressed:
                return await this.SuppressAsync(request, suppressed, activeMutes, now).ConfigureAwait(false);
            default:
                var send = (SendNow)decision;
                this.LogSent(request.Kind, send.Urgent, decision.UrgentQuotaExceeded);
                this.metrics?.Decision("send", send.Urgent ? "urgent" : send.Reason);
                if (send.Urgent)
                {
                    this.metrics?.Urgent(urgentReason ?? UrgentReasons.TimeCritical);
                }

                var result = await this.inner.SendAsync(request with { Urgent = send.Urgent, UrgentReason = send.Urgent ? urgentReason : null }, cancellationToken).ConfigureAwait(false);
                return decision.UrgentQuotaExceeded ? result with { GovernanceNote = NotifyMessages.UrgentDowngradedSent(current) } : result;
        }
    }

    private static OutboxResult QueuedResult(NotifyQueueRow row, string note, bool replayed, DateTimeOffset now) =>
        new(null, OutboxState.Pending, row.MessageRowId)
        {
            Governance = QueuedOutcome,
            QueueId = row.Id,
            ReleaseAt = row.ReleaseAt,
            ExpiresAt = row.ExpiresAt,
            GovernanceNote = note,
            AttemptedAt = now,
            Replayed = replayed,
        };

    private async Task<IReadOnlyList<MuteRule>> LoadMutesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (this.mutes is null)
        {
            return [];
        }

        return await this.mutes.ListActiveMuteRulesAsync(now, cancellationToken).ConfigureAwait(false);
    }

    private (bool Urgent, string? Reason) Urgency(OutboundRequest request, RunProvenance? run)
    {
        if (request.Urgent)
        {
            return (true, request.UrgentReason ?? UrgentReasons.TimeCritical);
        }

        return run is { AuthorKind: AuthorKinds.ScheduledTask, AuthorId: { } taskId } && this.isUrgentTask(taskId)
            ? (true, UrgentReasons.OwnerRequestedTime)
            : (false, null);
    }

    private async Task<OutboxResult> QueueAsync(OutboundRequest request, NotifyProducer producer, RunProvenance? run, QueueForDigest queued, NotifySettings current, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var row = new NotifyQueueRow
        {
            Id = EventIds.NewQueueId(),
            IdempotencyKey = request.IdempotencyKey,
            Kind = request.Kind.ToWire(),
            ChannelId = request.ChannelId,
            ProducerKey = producer.Key,
            ProducerKind = producer.Kind,
            ProducerLabel = producer.Label,
            RunId = run?.RunId,
            Reason = queued.Reason,
            ReleaseAt = queued.ReleaseAt,
            ExpiresAt = queued.ExpiresAt,
            State = NotifyQueueStates.Queued,
            AttachmentsJson = NotifyQueueRow.SerializeAttachments(request.Attachments),

            // Labelled now (inside the producing run); the digest re-bases these spans onto its excerpt.
            GroundingJson = GroundingSpanCodec.Serialize(this.grounding?.Compute(request)),
            CreatedAt = now,
            UpdatedAt = now,
        };
        var payload = new MessageRecord
        {
            UserId = "assistant",
            ChannelId = request.ChannelId,
            Role = "assistant",
            Content = request.PersistText ?? request.Text,
            Timestamp = now,
            MessageId = request.MessageId ?? Guid.NewGuid().ToString("N"),
            Category = MessageCategory.Deferred,
        };

        var inserted = await this.queue.EnqueueNotificationAsync(row, payload, cancellationToken).ConfigureAwait(false);
        if (inserted.Created && this.events is not null)
        {
            await this.events.QueuedAsync(inserted.Row, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogQueued(inserted.Row.Id, request.Kind, queued.Reason);
        this.metrics?.Decision("queue", queued.Reason);
        var note = NotifyMessages.Queued(queued, inserted.Row.Id, current, now, this.zone);
        return QueuedResult(inserted.Row, note, replayed: !inserted.Created, now);
    }

    private OutboxResult Reject(OutboundRequest request, RejectNotification rejected, NotifySettings current, NotifyBudgetCounts counts, DateTimeOffset now)
    {
        this.LogRejected(request.Kind, rejected.Reason, counts.SentLastMinute, counts.SentToday);
        this.metrics?.Decision("reject", rejected.Reason);

        // No Governance outcome: the producer must see a failure (tool error) or drop it (follow-up), never "queued".
        return new OutboxResult(null, OutboxState.Suppressed, null)
        {
            Rejection = NotifyMessages.Rejected(rejected, current),
            AttemptedAt = now,
        };
    }

    private async Task<OutboxResult> SuppressAsync(OutboundRequest request, SuppressNotification suppressed, IReadOnlyList<MuteRule> activeMutes, DateTimeOffset now)
    {
        var rule = suppressed.RuleId is null ? null : activeMutes.FirstOrDefault(m => string.Equals(m.Id, suppressed.RuleId, StringComparison.Ordinal));
        if (rule is not null && this.mutes is not null)
        {
            await this.mutes.RecordMuteHitAsync(rule.Id, now, CancellationToken.None).ConfigureAwait(false);
        }

        var note = rule is not null
            ? NotifyMessages.Muted(rule, this.zone)
            : NotifyMessages.Expired(suppressed.ReleaseAt ?? now, now, this.zone);
        if (this.events is not null)
        {
            await this.events.SuppressedAsync(request.Kind.ToWire(), request.ChannelId, suppressed.Reason, suppressed.RuleId, queueId: null, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogSuppressed(request.Kind, suppressed.Reason);
        this.metrics?.Decision("suppress", suppressed.Reason);
        if (rule is not null)
        {
            this.metrics?.MuteHit(rule.KeyType);
        }
        return new OutboxResult(null, OutboxState.Suppressed, null)
        {
            Governance = suppressed.Reason,
            GovernanceNote = note,
            Rejection = note,
            AttemptedAt = now,
        };
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "notify: {Kind} sent (urgent={Urgent}, urgentQuotaExceeded={UrgentQuotaExceeded})")]
    private partial void LogSent(OutboundKind kind, bool urgent, bool urgentQuotaExceeded);

    [LoggerMessage(Level = LogLevel.Information, Message = "notify: {Kind} queued as {QueueId} ({Reason})")]
    private partial void LogQueued(string queueId, OutboundKind kind, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "notify: {Kind} rejected ({Reason}; sentLastMinute={SentLastMinute}, sentToday={SentToday})")]
    private partial void LogRejected(OutboundKind kind, string reason, int sentLastMinute, int sentToday);

    [LoggerMessage(Level = LogLevel.Information, Message = "notify: {Kind} suppressed ({Reason})")]
    private partial void LogSuppressed(OutboundKind kind, string reason);
}
