using System.Diagnostics.CodeAnalysis;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Bridge.Channels;

/// <summary>A definitive delivery outcome remembered for one outbox id.</summary>
/// <param name="Ok">The channel accepted it.</param>
/// <param name="ErrorKind">Failure class when not ok.</param>
/// <param name="ProactiveResult">The client result returned for a proactive message (null for replies/notices).</param>
internal sealed record DeliveryOutcome(bool Ok, DeliveryErrorKind? ErrorKind, ProactiveMessageResult? ProactiveResult);

/// <summary>
/// Bounded LRU of <c>OutboxId → outcome</c> with a TTL (spec A3): a repeated <c>OutboxId</c> (an agent retry after a
/// reconnect) gets the cached answer instead of a second send. Only definitive outcomes are stored.
/// </summary>
internal sealed class DeliveryResultCache
{
    private readonly TimeProvider time;
    private readonly TimeSpan ttl;
    private readonly int capacity;
    private readonly Dictionary<string, LinkedListNode<Entry>> index = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> order = new();
    private readonly Lock gate = new();

    public DeliveryResultCache(TimeProvider time, TimeSpan ttl, int capacity = 1024)
    {
        this.time = time;
        this.ttl = ttl;
        this.capacity = Math.Max(1, capacity);
    }

    /// <summary>The outcome stored for <paramref name="outboxId"/> within the TTL.</summary>
    public bool TryGet(string outboxId, [NotNullWhen(true)] out DeliveryOutcome? outcome)
    {
        lock (this.gate)
        {
            if (this.index.TryGetValue(outboxId, out var node))
            {
                if (this.time.GetUtcNow() - node.Value.StoredAt < this.ttl)
                {
                    this.order.Remove(node);
                    this.order.AddFirst(node);
                    outcome = node.Value.Outcome;
                    return true;
                }

                this.order.Remove(node);
                this.index.Remove(outboxId);
            }
        }

        outcome = null;
        return false;
    }

    /// <summary>Stores (or refreshes) <paramref name="outcome"/>, evicting the least recently used entry when full.</summary>
    public void Set(string outboxId, DeliveryOutcome outcome)
    {
        lock (this.gate)
        {
            if (this.index.Remove(outboxId, out var existing))
            {
                this.order.Remove(existing);
            }

            this.index[outboxId] = this.order.AddFirst(new Entry(outboxId, outcome, this.time.GetUtcNow()));
            while (this.index.Count > this.capacity)
            {
                var last = this.order.Last!;
                this.order.RemoveLast();
                this.index.Remove(last.Value.OutboxId);
            }
        }
    }

    private sealed record Entry(string OutboxId, DeliveryOutcome Outcome, DateTimeOffset StoredAt);
}
