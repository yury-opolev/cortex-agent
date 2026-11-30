using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>
/// Records the governance events (spec §6). Payloads hold ids, enums, counts and times only — never message text,
/// keywords or labels. Best effort: a failed append is logged; nothing is recorded while storage is locked.
/// </summary>
public sealed partial class NotifyEventRecorder
{
    private readonly IEventLog log;
    private readonly TimeProvider time;
    private readonly ILogger<NotifyEventRecorder> logger;
    private readonly IStorageState? storage;

    /// <summary>Creates the recorder.</summary>
    public NotifyEventRecorder(IEventLog log, TimeProvider time, ILogger<NotifyEventRecorder> logger, IStorageState? storage = null)
    {
        this.log = log;
        this.time = time;
        this.logger = logger;
        this.storage = storage;
    }

    /// <summary><c>notify_queued</c> for <paramref name="row"/>.</summary>
    public Task QueuedAsync(NotifyQueueRow row, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        return this.AppendAsync(EventTypes.NotifyQueued, row.ChannelId, "notify_queued:" + row.Id, new JsonObject
        {
            ["queueId"] = row.Id,
            ["kind"] = row.Kind,
            ["reason"] = row.Reason,
            ["releaseAt"] = SqliteDateTimeText.Format(row.ReleaseAt),
            ["producerKind"] = row.ProducerKind,
        }, cancellationToken);
    }

    /// <summary><c>notify_suppressed</c>; <paramref name="queueId"/> is set when a queued item expired.</summary>
    public Task SuppressedAsync(string kind, string channelId, string reason, string? ruleId, string? queueId, CancellationToken cancellationToken)
    {
        var payload = new JsonObject { ["kind"] = kind, ["reason"] = reason };
        if (ruleId is not null)
        {
            payload["ruleId"] = ruleId;
        }

        if (queueId is not null)
        {
            payload["queueId"] = queueId;
        }

        return this.AppendAsync(EventTypes.NotifySuppressed, channelId, queueId is null ? null : "notify_suppressed:" + queueId, payload, cancellationToken);
    }

    /// <summary><c>notify_digested</c> for the digest row <paramref name="digestOutboxId"/>.</summary>
    public Task DigestedAsync(string digestOutboxId, string channelId, IReadOnlyList<NotifyQueueRow> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        return this.AppendAsync(EventTypes.NotifyDigested, channelId, "notify_digested:" + digestOutboxId, new JsonObject
        {
            ["digestOutboxId"] = digestOutboxId,
            ["items"] = items.Count,
            ["itemIds"] = new JsonArray([.. items.Select(item => (JsonNode?)JsonValue.Create(item.Id))]),
            ["queuedFrom"] = items.Count == 0 ? null : SqliteDateTimeText.Format(items.Min(item => item.CreatedAt)),
            ["queuedTo"] = items.Count == 0 ? null : SqliteDateTimeText.Format(items.Max(item => item.CreatedAt)),
        }, cancellationToken);
    }

    /// <summary><c>notify_mute_added</c> (no channel: owner settings survive history erasure).</summary>
    public Task MuteAddedAsync(MuteRule rule, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var payload = new JsonObject { ["ruleId"] = rule.Id, ["keyType"] = rule.KeyType, ["createdBy"] = rule.CreatedBy };
        if (rule.ExpiresAt is { } expires)
        {
            payload["expiresAt"] = SqliteDateTimeText.Format(expires);
        }

        return this.AppendAsync(EventTypes.NotifyMuteAdded, null, "notify_mute_added:" + rule.Id, payload, cancellationToken);
    }

    /// <summary><c>notify_mute_removed</c>; <paramref name="by"/> is a <see cref="MuteCreators"/> value.</summary>
    public Task MuteRemovedAsync(string ruleId, string by, CancellationToken cancellationToken) =>
        this.AppendAsync(EventTypes.NotifyMuteRemoved, null, "notify_mute_removed:" + ruleId, new JsonObject { ["ruleId"] = ruleId, ["by"] = by }, cancellationToken);

    private async Task AppendAsync(string type, string? channelId, string? idempotencyKey, JsonObject payload, CancellationToken cancellationToken)
    {
        if (this.storage is { CanServeWithoutWaiting: false })
        {
            this.LogSkipped(type);
            return;
        }

        try
        {
            await this.log.AppendAsync(
                EventDraft.ForRun(type, RunScope.Current) with
                {
                    ChannelId = channelId,
                    IdempotencyKey = idempotencyKey,
                    Ts = this.time.GetUtcNow(),
                    Payload = payload,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.LogFailed(type, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Skipped recording {EventType}: storage is not open")]
    private partial void LogSkipped(string eventType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not record {EventType}: {Error}")]
    private partial void LogFailed(string eventType, string error);
}
