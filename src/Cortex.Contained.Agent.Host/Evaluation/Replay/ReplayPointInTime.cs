using Cortex.Contained.Agent.Host.Events;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>
/// The event log as it was at a decision point, for <c>DeliveriesProjection</c>: only sends attempted before the
/// point, and their state masked as <see cref="ReplayState"/> (an acknowledgement that came later must not leak).
/// Read-only. Reply grounding is not reconstructed (that projection is not used by the replay).
/// </summary>
public sealed class AsOfEventLog : IEventLog
{
    /// <summary>Rows read per query: deliveries after the point are dropped, so read far more than the projection shows.</summary>
    public const int WideLimit = 20_000;

    public const string ReplayState = "attempted";

    private readonly IEventLog inner;
    private readonly DateTimeOffset asOf;

    public AsOfEventLog(IEventLog inner, DateTimeOffset asOf)
    {
        this.inner = inner;
        this.asOf = asOf;
    }

    public Task<string> AppendAsync(EventDraft draft, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The replay event log is read-only.");

    public Task<EventRecord?> GetAsync(string eventId, CancellationToken cancellationToken) => this.inner.GetAsync(eventId, cancellationToken);

    public Task<IReadOnlyList<EventRecord>> ListRunAsync(string runId, CancellationToken cancellationToken) => this.inner.ListRunAsync(runId, cancellationToken);

    public Task<IReadOnlyList<EventRecord>> ListOperationAsync(string operationId, CancellationToken cancellationToken) => this.inner.ListOperationAsync(operationId, cancellationToken);

    public Task<string?> FindMessageEventIdAsync(long messageRowId, CancellationToken cancellationToken) => this.inner.FindMessageEventIdAsync(messageRowId, cancellationToken);

    public async Task<IReadOnlyList<RecentDelivery>> ListRecentDeliveriesAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken)
    {
        var all = await this.inner.ListRecentDeliveriesAsync(since, WideLimit, cancellationToken).ConfigureAwait(false);
        return [.. all.Where(d => d.AttemptedAt < this.asOf).Select(d => d with { State = ReplayState }).Take(limit)];
    }

    public Task<LastReplyGrounding?> GetLastReplyGroundingAsync(string channelId, DateTimeOffset since, CancellationToken cancellationToken) =>
        Task.FromResult<LastReplyGrounding?>(null);
}

/// <summary>A clock stopped at a decision point (the owner clock and state snapshot of the replayed request).</summary>
public sealed class FixedTimeProvider : TimeProvider
{
    private readonly DateTimeOffset now;

    public FixedTimeProvider(DateTimeOffset now)
    {
        this.now = now;
    }

    public override DateTimeOffset GetUtcNow() => this.now;
}

/// <summary>Options that never change (replay construction and tests).</summary>
public sealed class FixedOptionsMonitor<T> : IOptionsMonitor<T>
{
    public FixedOptionsMonitor(T value)
    {
        this.CurrentValue = value;
    }

    public T CurrentValue { get; }

    public T Get(string? name) => this.CurrentValue;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
