using System.Text.Json.Nodes;

namespace Cortex.Contained.Agent.Host.Events;

/// <summary>
/// The append-only provenance log in <c>messages.db</c>. Appends go through the store's single
/// writer; reads use separate read-only connections.
/// </summary>
public interface IEventLog
{
    /// <summary>
    /// Appends <paramref name="draft"/> in its own writer transaction and returns its ID. With an
    /// <see cref="EventDraft.IdempotencyKey"/> already used, returns the existing event's ID.
    /// </summary>
    Task<string> AppendAsync(EventDraft draft, CancellationToken cancellationToken);

    /// <summary>The event with <paramref name="eventId"/>, or null.</summary>
    Task<EventRecord?> GetAsync(string eventId, CancellationToken cancellationToken);

    /// <summary>Every event of run <paramref name="runId"/>, oldest first.</summary>
    Task<IReadOnlyList<EventRecord>> ListRunAsync(string runId, CancellationToken cancellationToken);

    /// <summary>Every event of send operation <paramref name="operationId"/>, oldest first.</summary>
    Task<IReadOnlyList<EventRecord>> ListOperationAsync(string operationId, CancellationToken cancellationToken);

    /// <summary>The first event that describes stored message row <paramref name="messageRowId"/>, or null.</summary>
    Task<string?> FindMessageEventIdAsync(long messageRowId, CancellationToken cancellationToken);

    /// <summary>
    /// Sends attempted at or after <paramref name="since"/>, newest first, at most <paramref name="limit"/>,
    /// excluding ordinary replies of the main agent (<c>via=reply</c> by <c>main</c>), which are already in history.
    /// </summary>
    Task<IReadOnlyList<RecentDelivery>> ListRecentDeliveriesAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// The newest labelled reply (<c>delivery_attempted</c> with <c>via=reply</c> and a <c>grounding</c> payload) on
    /// <paramref name="channelId"/> at or after <paramref name="since"/>, or null.
    /// </summary>
    Task<LastReplyGrounding?> GetLastReplyGroundingAsync(string channelId, DateTimeOffset since, CancellationToken cancellationToken);
}

/// <summary>The grounding labels of a reply and the payload row they resolve against.</summary>
/// <param name="Grounding">The <c>delivery_attempted.grounding</c> payload.</param>
/// <param name="MessageRowId">The reply's <c>Messages</c> row, when recorded.</param>
public sealed record LastReplyGrounding(JsonObject Grounding, long? MessageRowId);
