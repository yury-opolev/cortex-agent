using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Persistence of the <c>NotifyQueue</c> table and the governance budget (implemented by <see cref="MessageStore"/>).</summary>
public interface INotifyQueueStore
{
    /// <summary>In one transaction: when the key is free, stores <paramref name="payload"/> and <paramref name="row"/>; otherwise returns the existing row.</summary>
    Task<NotifyQueueInsertResult> EnqueueNotificationAsync(NotifyQueueRow row, MessageRecord payload, CancellationToken cancellationToken);

    /// <summary>The row with <paramref name="queueId"/>, or null.</summary>
    Task<NotifyQueueRow?> GetNotificationAsync(string queueId, CancellationToken cancellationToken);

    /// <summary>The row with <paramref name="idempotencyKey"/>, or null.</summary>
    Task<NotifyQueueRow?> GetNotificationByKeyAsync(string idempotencyKey, CancellationToken cancellationToken);

    /// <summary>
    /// The origin channel recorded on the insert event of each message row (the channel of the run that queued it); rows
    /// stored outside a run, or before origins were recorded, are absent.
    /// </summary>
    Task<IReadOnlyDictionary<long, string>> GetNotificationOriginsAsync(IReadOnlyList<long> messageRowIds, CancellationToken cancellationToken);

    /// <summary>Queued rows, oldest first.</summary>
    Task<IReadOnlyList<NotifyQueueRow>> ListQueuedNotificationsAsync(int limit, CancellationToken cancellationToken);

    /// <summary>Number of queued rows.</summary>
    Task<int> CountQueuedNotificationsAsync(CancellationToken cancellationToken);

    /// <summary>Earliest release time of a queued row, or null.</summary>
    Task<DateTimeOffset?> GetNextReleaseAtAsync(CancellationToken cancellationToken);

    /// <summary>Queued rows → <c>digested</c> (payload → <c>Proactive</c>); returns how many changed.</summary>
    Task<int> MarkNotificationsDigestedAsync(IReadOnlyList<string> queueIds, string digestOutboxId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>A queued row → <c>expired</c> (payload → <c>Undelivered</c>); false when it was not queued.</summary>
    Task<bool> ExpireNotificationAsync(string queueId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>
    /// A failed digest's items (<c>digested</c> with that <paramref name="digestOutboxId"/>) → <c>queued</c> again
    /// (payload → <c>Deferred</c>), or <c>expired</c> (payload → <c>Undelivered</c>) when already past their expiry.
    /// </summary>
    Task<NotifyRequeueResult> RequeueDigestedNotificationsAsync(string digestOutboxId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>A queued row → <c>suppressed</c> (payload → <c>Undelivered</c>); false when it was not queued.</summary>
    Task<bool> SuppressNotificationAsync(string queueId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Live <c>proactive|followup|digest</c> outbox rows     since <paramref name="dayStart"/> / <paramref name="minuteAgo"/>.</summary>
        Task<NotifyBudgetCounts> CountNotifyBudgetAsync(DateTimeOffset dayStart, DateTimeOffset minuteAgo, CancellationToken cancellationToken);

    /// <summary>Channel of the newest owner message (role user, category Normal), or null.</summary>
    Task<string?> GetLatestOwnerChannelAsync(CancellationToken cancellationToken);

    /// <summary>Deletes settled rows last updated before <paramref name="updatedBefore"/>.</summary>
    Task<int> PruneNotificationsAsync(DateTimeOffset updatedBefore, CancellationToken cancellationToken);
}
