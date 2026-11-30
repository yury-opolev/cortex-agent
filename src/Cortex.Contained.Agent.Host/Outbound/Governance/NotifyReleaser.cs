using System.Security.Cryptography;
using System.Text;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Outcome of one release.</summary>
/// <param name="Digested">Items delivered in the digest.</param>
/// <param name="Expired">Items dropped as expired.</param>
/// <param name="DigestOutboxId">The digest's outbox row, when one was sent.</param>
public sealed record NotifyReleaseResult(int Digested, int Expired, string? DigestOutboxId);

/// <summary>
/// Releases the governance queue (spec §2.6–2.7): expired items are dropped (<c>Undelivered</c>), due items — all
/// items when forced or when governance is off — are rendered into one code-built digest and sent through the
/// (ungoverned) outbox as kind <c>digest</c> in a <c>system</c> run. The digest's idempotency key hashes its item ids,
/// so a crash between send and bookkeeping replays instead of resending. Serialised by a semaphore (tick vs Bridge).
/// </summary>
public sealed partial class NotifyReleaser : IDisposable
{
    /// <summary>Label of the digest run (shown in the deliveries projection).</summary>
    public const string DigestRunLabel = "notification digest";

    private const int MaxBatch = 500;
    private const string FallbackChannel = "webchat-default";
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    private readonly INotifyQueueStore queue;
    private readonly IOutboxStore outboxStore;
    private readonly IOutbox outbox;
    private readonly Func<NotifySettings> settings;
    private readonly TimeProvider time;
    private readonly TimeZoneInfo zone;
    private readonly ILogger<NotifyReleaser> logger;
    private readonly NotifyEventRecorder? events;
    private readonly NotifyMetrics? metrics;
    private readonly IMuteRuleStore? mutes;
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset lastPrune = DateTimeOffset.MinValue;

    /// <summary>Creates the releaser; <paramref name="outbox"/> must be the inner (ungoverned) outbox.</summary>
    public NotifyReleaser(
        INotifyQueueStore queue,
        IOutboxStore outboxStore,
        IOutbox outbox,
        Func<NotifySettings> settings,
        TimeProvider time,
        TimeZoneInfo zone,
        ILogger<NotifyReleaser> logger,
        NotifyEventRecorder? events = null,
        NotifyMetrics? metrics = null,
        IMuteRuleStore? mutes = null)
    {
        this.queue = queue;
        this.outboxStore = outboxStore;
        this.outbox = outbox;
        this.settings = settings;
        this.time = time;
        this.zone = zone;
        this.logger = logger;
        this.events = events;
        this.metrics = metrics;
        this.mutes = mutes;
    }

    /// <summary>One release pass; <paramref name="force"/> digests every queued item now ("Send digest now").</summary>
    public async Task<NotifyReleaseResult> ReleaseAsync(bool force, CancellationToken cancellationToken)
    {
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await this.ReleaseLockedAsync(force, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this.gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => this.gate.Dispose();

    /// <summary>Idempotency key of a digest of <paramref name="rows"/> (stable for the same item set).</summary>
    internal static string DigestKey(IEnumerable<NotifyQueueRow> rows)
    {
        var ids = string.Join(',', rows.Select(row => row.Id).Order(StringComparer.Ordinal));
        return "digest:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ids)))[..32];
    }

    /// <summary>Voice channels never receive a digest.</summary>
    internal static bool IsVoice(string channelId) => channelId is "voice-default" or "discord-voice";

    private async Task<NotifyReleaseResult> ReleaseLockedAsync(bool force, CancellationToken cancellationToken)
    {
        var now = this.time.GetUtcNow();
        var current = this.settings();
        var expired = 0;
        var due = new List<NotifyQueueRow>();
        var queuedRows = await this.queue.ListQueuedNotificationsAsync(MaxBatch, cancellationToken).ConfigureAwait(false);
        foreach (var row in queuedRows)
        {
            if (row.ExpiresAt <= now)
            {
                if (await this.queue.ExpireNotificationAsync(row.Id, now, cancellationToken).ConfigureAwait(false))
                {
                    expired++;
                    if (this.events is not null)
                    {
                        await this.events.SuppressedAsync(row.Kind, row.ChannelId, NotifyReasons.Expired, null, row.Id, CancellationToken.None).ConfigureAwait(false);
                    }
                }

                continue;
            }

            if (force || !current.Enabled || row.ReleaseAt <= now)
            {
                due.Add(row);
            }
        }

        await this.PruneAsync(now, current, cancellationToken).ConfigureAwait(false);
        this.metrics?.Expired(expired);
        var activeMutes = this.mutes is null || due.Count == 0 ? [] : await this.mutes.ListActiveMuteRulesAsync(now, cancellationToken).ConfigureAwait(false);
        var muted = 0;
        var items = new List<QueuedNotification>(due.Count);
        var included = new List<NotifyQueueRow>(due.Count);
        foreach (var row in due)
        {
            // Null when the payload was erased meanwhile; the purge removes such rows.
            var text = await this.outboxStore.GetOutboxPayloadTextAsync(row.MessageRowId, cancellationToken).ConfigureAwait(false);
            if (text is null)
            {
                continue;
            }

            // A mute created after the item was queued still applies: the owner said not to be told.
            var rule = activeMutes.FirstOrDefault(candidate => MuteMatcher.Matches(candidate, row.ProducerKey, text));
            if (rule is not null)
            {
                if (await this.queue.SuppressNotificationAsync(row.Id, now, cancellationToken).ConfigureAwait(false))
                {
                    muted++;
                    await this.mutes!.RecordMuteHitAsync(rule.Id, now, CancellationToken.None).ConfigureAwait(false);
                    this.metrics?.Decision("suppress", NotifyReasons.Muted);
                    this.metrics?.MuteHit(rule.KeyType);
                    if (this.events is not null)
                    {
                        await this.events.SuppressedAsync(row.Kind, row.ChannelId, NotifyReasons.Muted, rule.Id, row.Id, CancellationToken.None).ConfigureAwait(false);
                    }
                }

                continue;
            }

            items.Add(new QueuedNotification(row.Id, row.CreatedAt, row.ProducerLabel ?? row.ProducerKind, text, NotifyQueueRow.DeserializeAttachments(row.AttachmentsJson), GroundingSpanCodec.Deserialize(row.GroundingJson)));
            included.Add(row);
        }

        if (items.Count == 0)
        {
            if (expired > 0)
            {
                this.LogExpired(expired);
            }

            this.metrics?.QueueDepth(queuedRows.Count - expired - muted);
            return new NotifyReleaseResult(0, expired, null);
        }

        var digest = NotifyDigestComposer.Compose(items, new NotifyDigestLimits(current.DigestItemChars, current.DigestMaxChars), this.zone);
        var channel = await this.PickChannelAsync(current, included, cancellationToken).ConfigureAwait(false);
        using var run = RunScope.Begin(new RunProvenance(EventIds.NewRunId(), AuthorKinds.System, null, channel, DigestRunLabel));
        var sent = await this.outbox.SendAsync(
            new OutboundRequest
            {
                Kind = OutboundKind.Digest,
                ChannelId = channel,
                IdempotencyKey = await this.FreeDigestKeyAsync(included, cancellationToken).ConfigureAwait(false),
                Text = digest.Text,
                Attachments = digest.Attachments.Count > 0 ? digest.Attachments : null,
                CorrelationId = Guid.NewGuid().ToString("N"),
                Category = MessageCategory.Proactive,
                Grounding = digest.Grounding,
            },
            CancellationToken.None).ConfigureAwait(false);
        var digestId = sent.OutboxId ?? sent.OperationId ?? "passthrough";
        if (!sent.ReachedOrUnconfirmed)
        {
            // Pending (retry), sending, failed or suppressed: nothing reached the owner, so the items stay queued for the next tick.
            this.LogDigestNotSent(digestId, sent.State.ToWire(), included.Count);
            this.metrics?.QueueDepth(Math.Max(0, queuedRows.Count - expired - muted));
            return new NotifyReleaseResult(0, expired, null);
        }

        await this.queue.MarkNotificationsDigestedAsync(included.ConvertAll(row => row.Id), digestId, now, CancellationToken.None).ConfigureAwait(false);
        if (this.events is not null)
        {
            await this.events.DigestedAsync(digestId, channel, included, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogDigested(digestId, included.Count, expired);
        this.metrics?.Digest(included.Count);
        this.metrics?.QueueDepth(Math.Max(0, queuedRows.Count - expired - muted - included.Count));
        return new NotifyReleaseResult(included.Count, expired, digestId);
    }

    private async Task<string> FreeDigestKeyAsync(List<NotifyQueueRow> rows, CancellationToken cancellationToken)
    {
        // A failed digest keeps its key forever, so a retry of the same item set needs a fresh one; any other state replays.
        var baseKey = DigestKey(rows);
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var key = attempt == 0 ? baseKey : baseKey + ":" + attempt.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var existing = await this.outboxStore.GetOutboxByKeyAsync(key, cancellationToken).ConfigureAwait(false);
            if (existing is null || existing.State is not (OutboxState.Failed or OutboxState.Suppressed))
            {
                return key;
            }
        }

        return baseKey + ":" + Guid.NewGuid().ToString("N");
    }

    private async Task<string> PickChannelAsync(NotifySettings current, List<NotifyQueueRow> rows, CancellationToken cancellationToken)
    {
        if (current.DefaultChannel is { } configured)
        {
            return configured;
        }

        var latest = await this.queue.GetLatestOwnerChannelAsync(cancellationToken).ConfigureAwait(false);
        if (latest is not null && !IsVoice(latest))
        {
            return latest;
        }

        return rows.Select(row => row.ChannelId).FirstOrDefault(channel => !IsVoice(channel)) ?? FallbackChannel;
    }

    private async Task PruneAsync(DateTimeOffset now, NotifySettings current, CancellationToken cancellationToken)
    {
        if (now - this.lastPrune < PruneInterval)
        {
            return;
        }

        this.lastPrune = now;
        await this.queue.PruneNotificationsAsync(now.AddDays(-current.RetentionDays), cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "notify: digest {DigestId} sent with {Items} item(s); {Expired} expired")]
    private partial void LogDigested(string digestId, int items, int expired);

    [LoggerMessage(Level = LogLevel.Warning, Message = "notify: digest {DigestId} is {State}; {Items} item(s) stay queued")]
    private partial void LogDigestNotSent(string digestId, string state, int items);

    [LoggerMessage(Level = LogLevel.Information, Message = "notify: {Expired} queued item(s) expired")]
    private partial void LogExpired(int expired);
}
