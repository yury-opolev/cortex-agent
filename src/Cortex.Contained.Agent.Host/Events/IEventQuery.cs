namespace Cortex.Contained.Agent.Host.Events;

/// <summary>Reads of the event log by type and time (index <c>ix_events_type_ts</c>); implemented by <c>MessageStore</c>.</summary>
public interface IEventQuery
{
    /// <summary>
    /// Events whose type is one of <paramref name="types"/> with <paramref name="rangeStart"/> ≤ Ts &lt; <paramref name="rangeEnd"/>,
    /// newest first, at most <paramref name="limit"/>.
    /// </summary>
    Task<IReadOnlyList<EventRecord>> ListByTypesAsync(IReadOnlyCollection<string> types, DateTimeOffset rangeStart, DateTimeOffset rangeEnd, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// First attempts (<c>delivery_attempted</c>, attempt 1 or none) with <c>grounding.counts.ungrounded &gt; 0</c> and
    /// <paramref name="rangeStart"/> ≤ Ts &lt; <paramref name="rangeEnd"/>, newest first, at most <paramref name="limit"/>.
    /// </summary>
    Task<IReadOnlyList<EventRecord>> ListUngroundedDeliveriesAsync(DateTimeOffset rangeStart, DateTimeOffset rangeEnd, int limit, CancellationToken cancellationToken);
}
