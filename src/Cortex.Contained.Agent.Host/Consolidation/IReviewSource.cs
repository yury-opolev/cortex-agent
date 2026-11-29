using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>The day's conversation for the reviewer (implemented by <c>MessageStore</c>).</summary>
public interface IReviewSource
{
    /// <summary>
    /// Owner and assistant rows (categories Normal and Proactive) with <paramref name="rangeStart"/> ≤ Timestamp &lt;
    /// <paramref name="rangeEnd"/>, ordered by channel then id, at most <paramref name="limit"/>.
    /// </summary>
    Task<IReadOnlyList<MessageRecord>> ListConversationMessagesAsync(DateTimeOffset rangeStart, DateTimeOffset rangeEnd, int limit, CancellationToken cancellationToken);
}
