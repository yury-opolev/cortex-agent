using System.Diagnostics.Metrics;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>
/// Meter <c>Cortex.Outbound</c> (spec C1): counts and ids only, never text. Reply-rule instruments are recorded by
/// <c>ReplyOutcomeRecorder</c> (Part D).
/// </summary>
public sealed class OutboundMetrics : IDisposable
{
    /// <summary>Meter name.</summary>
    public const string MeterName = "Cortex.Outbound";

    private readonly Meter meter = new(MeterName);
    private readonly Counter<long> enqueued;
    private readonly Counter<long> terminal;
    private readonly Counter<long> suppressed;
    private readonly Counter<long> retries;
    private readonly Histogram<double> ackLatency;
    private readonly Counter<long> replyOutcome;
    private readonly Counter<long> replyNudges;
    private readonly Counter<long> replyFallbacks;

    /// <summary>Creates the instruments; <paramref name="breaker"/> backs the per-channel breaker-state gauge.</summary>
    public OutboundMetrics(ChannelCircuitBreaker? breaker = null)
    {
        this.enqueued = this.meter.CreateCounter<long>("outbox.enqueued");
        this.terminal = this.meter.CreateCounter<long>("outbox.terminal");
        this.suppressed = this.meter.CreateCounter<long>("outbox.suppressed");
        this.retries = this.meter.CreateCounter<long>("outbox.retries");
        this.ackLatency = this.meter.CreateHistogram<double>("outbox.ack_latency_ms", unit: "ms");
        this.replyOutcome = this.meter.CreateCounter<long>("reply.outcome");
        this.replyNudges = this.meter.CreateCounter<long>("reply.nudges");
        this.replyFallbacks = this.meter.CreateCounter<long>("reply.fallbacks");
        if (breaker is not null)
        {
            this.meter.CreateObservableGauge("outbox.breaker_state", () => breaker.Snapshot()
                .Select(s => new Measurement<int>(s.Open ? 1 : 0, new KeyValuePair<string, object?>("channel", s.ChannelId))));
        }
    }

    /// <summary>A row was written.</summary>
    public void Enqueued(OutboundKind kind) => this.enqueued.Add(1, new KeyValuePair<string, object?>("kind", kind.ToWire()));

    /// <summary>A row reached a settled state.</summary>
    public void Terminal(OutboundKind kind, OutboxState state) =>
        this.terminal.Add(1, new KeyValuePair<string, object?>("kind", kind.ToWire()), new KeyValuePair<string, object?>("state", state.ToWire()));

    /// <summary>A send was suppressed.</summary>
    public void Suppressed(string reason) => this.suppressed.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>A row was scheduled for another attempt.</summary>
    public void Retried(OutboundKind kind) => this.retries.Add(1, new KeyValuePair<string, object?>("kind", kind.ToWire()));

    /// <summary>Time from insert to a definitive answer.</summary>
    public void AckLatency(OutboundKind kind, TimeSpan latency) =>
        this.ackLatency.Record(latency.TotalMilliseconds, new KeyValuePair<string, object?>("kind", kind.ToWire()));

    /// <summary>A directed turn's outcome (and its nudge/fallback).</summary>
    public void ReplyOutcome(string outcome, bool nudged)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        this.replyOutcome.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        if (nudged)
        {
            this.replyNudges.Add(1);
        }

        if (outcome.StartsWith("fallback_", StringComparison.Ordinal))
        {
            this.replyFallbacks.Add(1, new KeyValuePair<string, object?>("kind", outcome));
        }
    }

    /// <inheritdoc />
    public void Dispose() => this.meter.Dispose();
}
