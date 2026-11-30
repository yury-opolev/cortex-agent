using System.Collections.Concurrent;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Result of <see cref="ChannelCircuitBreaker.TryAcquire"/>.</summary>
/// <param name="Allowed">The send may go out (closed, or the single half-open probe).</param>
/// <param name="OpenUntil">When blocked: the end of the current open period.</param>
public readonly record struct BreakerDecision(bool Allowed, DateTimeOffset? OpenUntil)
{
    /// <summary>Allowed.</summary>
    public static BreakerDecision Allow => new(true, null);
}

/// <summary>
/// Per-channel circuit breaker (spec A4), in memory by design (resets on restart). Opens after
/// <c>FailureThreshold</c> consecutive failed/ambiguous outcomes for <c>OpenSeconds</c>, then lets exactly one probe
/// through; a failed probe re-opens for twice as long (capped at <c>MaxOpenSeconds</c>), a success closes it.
/// </summary>
public sealed class ChannelCircuitBreaker
{
    private readonly Func<OutboxBreakerOptions> options;
    private readonly TimeProvider time;
    private readonly ConcurrentDictionary<string, BreakerState> states = new(StringComparer.Ordinal);

    /// <summary>Creates a breaker reading its thresholds from <paramref name="options"/> on every decision.</summary>
    public ChannelCircuitBreaker(Func<OutboxBreakerOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        this.options = options;
        this.time = time;
    }

    /// <summary>Asks to send one policy-gated message to <paramref name="channelId"/>.</summary>
    public BreakerDecision TryAcquire(string channelId)
    {
        var state = this.StateFor(channelId);
        lock (state)
        {
            if (state.OpenUntil is not { } until)
            {
                return BreakerDecision.Allow;
            }

            if (this.time.GetUtcNow() < until || state.ProbeInFlight)
            {
                return new BreakerDecision(false, until);
            }

            state.ProbeInFlight = true;
            return BreakerDecision.Allow;
        }
    }

    /// <summary>A send to <paramref name="channelId"/> reached the Bridge: close the breaker.</summary>
    public void RecordSuccess(string channelId)
    {
        var state = this.StateFor(channelId);
        lock (state)
        {
            state.ConsecutiveFailures = 0;
            state.OpenUntil = null;
            state.OpenFor = TimeSpan.Zero;
            state.ProbeInFlight = false;
        }
    }

    /// <summary>A send to <paramref name="channelId"/> ended failed or ambiguous.</summary>
    public void RecordFailure(string channelId)
    {
        var settings = this.options();
        var now = this.time.GetUtcNow();
        var state = this.StateFor(channelId);
        lock (state)
        {
            if (state.ProbeInFlight || (state.OpenUntil is { } until && now >= until))
            {
                var doubled = Math.Max(settings.OpenSeconds, state.OpenFor.TotalSeconds * 2);
                state.OpenFor = TimeSpan.FromSeconds(Math.Min(settings.MaxOpenSeconds, doubled));
                state.OpenUntil = now + state.OpenFor;
                state.ProbeInFlight = false;
                return;
            }

            state.ConsecutiveFailures++;
            if (state.OpenUntil is null && state.ConsecutiveFailures >= settings.FailureThreshold)
            {
                state.OpenFor = TimeSpan.FromSeconds(settings.OpenSeconds);
                state.OpenUntil = now + state.OpenFor;
            }
        }
    }

    /// <summary>A send ended neither way (still pending, expired): release the half-open probe slot.</summary>
    public void RecordNeutral(string channelId)
    {
        var state = this.StateFor(channelId);
        lock (state)
        {
            state.ProbeInFlight = false;
        }
    }

    /// <summary>Channels with an open (or half-open) breaker right now, for the state gauge.</summary>
    public IReadOnlyList<(string ChannelId, bool Open)> Snapshot()
    {
        var now = this.time.GetUtcNow();
        return this.states.Select(kv =>
        {
            lock (kv.Value)
            {
                return (kv.Key, kv.Value.OpenUntil is not null && (now < kv.Value.OpenUntil || kv.Value.ProbeInFlight));
            }
        }).ToList();
    }

    private BreakerState StateFor(string channelId) => this.states.GetOrAdd(channelId, static _ => new BreakerState());

    private sealed class BreakerState
    {
        public int ConsecutiveFailures { get; set; }

        public DateTimeOffset? OpenUntil { get; set; }

        public TimeSpan OpenFor { get; set; }

        public bool ProbeInFlight { get; set; }
    }
}
