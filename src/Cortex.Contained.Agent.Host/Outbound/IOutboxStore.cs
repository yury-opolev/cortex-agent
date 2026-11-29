using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Persistence of the <c>Outbox</c> table (implemented by <see cref="MessageStore"/>).</summary>
public interface IOutboxStore
{
    /// <summary>
    /// In one transaction: when <paramref name="row"/>'s idempotency key is free, inserts
    /// <paramref name="payload"/> (if any) into <c>Messages</c> and the row with its <c>MessageRowId</c>;
    /// otherwise returns the existing row and writes nothing.
    /// </summary>
    Task<OutboxInsertResult> InsertOutboxAsync(OutboxRow row, MessageRecord? payload, CancellationToken cancellationToken);

    /// <summary>The row with <paramref name="outboxId"/>, or null.</summary>
    Task<OutboxRow?> GetOutboxAsync(string outboxId, CancellationToken cancellationToken);

    /// <summary>The row with <paramref name="idempotencyKey"/>, or null.</summary>
    Task<OutboxRow?> GetOutboxByKeyAsync(string idempotencyKey, CancellationToken cancellationToken);

    /// <summary>Applies <paramref name="transition"/> when the row is still in its <c>From</c> state; false otherwise.</summary>
    Task<bool> TransitionOutboxAsync(OutboxTransition transition, CancellationToken cancellationToken);

    /// <summary>Rows in <paramref name="state"/>, oldest first, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<OutboxRow>> ListOutboxByStateAsync(OutboxState state, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// <c>sent</c> rows still awaiting a Bridge report (<c>AckMode='report'</c>) last updated at or before
    /// <paramref name="updatedBefore"/>, oldest first (legacy-terminal <c>sent</c> rows are never returned).
    /// </summary>
    Task<IReadOnlyList<OutboxRow>> ListOutboxAwaitingReportAsync(DateTimeOffset updatedBefore, int limit, CancellationToken cancellationToken);

    /// <summary>Newest live row (pending/sending/sent/delivered/ambiguous) with the same channel, hash and scope created at or after <paramref name="since"/>.</summary>
    Task<OutboxRow?> FindOutboxDuplicateAsync(string channelId, string contentHash, string dedupScope, DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>Non-suppressed policy-gated rows (proactive/greeting/followup) in <paramref name="scope"/> created at or after <paramref name="since"/>.</summary>
    Task<int> CountProactiveOutboxAsync(OutboxCountScope scope, DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>Content of payload row <paramref name="messageRowId"/>, or null when it is gone (erased).</summary>
    Task<string?> GetOutboxPayloadTextAsync(long messageRowId, CancellationToken cancellationToken);

    /// <summary>Deletes rows not pending/sending whose <c>UpdatedAt</c> is before <paramref name="updatedBefore"/>.</summary>
    Task<int> PruneOutboxAsync(DateTimeOffset updatedBefore, CancellationToken cancellationToken);
}
