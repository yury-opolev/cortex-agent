using System.Diagnostics.Metrics;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>Meter <c>Cortex.Grounding</c> (spec §8): counts, enum tags and timings only — never values or text.</summary>
public sealed class GroundingMetrics : IDisposable
{
    /// <summary>Meter name.</summary>
    public const string MeterName = "Cortex.Grounding";

    private readonly Meter meter = new(MeterName);
    private readonly Counter<long> checkedSends;
    private readonly Counter<long> values;
    private readonly Counter<long> partial;
    private readonly Histogram<double> checkMs;
    private readonly Counter<long> extractFailures;
    private readonly Counter<long> cacheEvictions;
    private int cacheRuns;

    /// <summary>Creates the instruments.</summary>
    public GroundingMetrics()
    {
        this.checkedSends = this.meter.CreateCounter<long>("grounding.checked");
        this.values = this.meter.CreateCounter<long>("grounding.values");
        this.partial = this.meter.CreateCounter<long>("grounding.partial");
        this.checkMs = this.meter.CreateHistogram<double>("grounding.check_ms");
        this.extractFailures = this.meter.CreateCounter<long>("grounding.extract_failures");
        this.cacheEvictions = this.meter.CreateCounter<long>("grounding.cache_evictions");
        this.meter.CreateObservableGauge("grounding.cache_runs", () => Volatile.Read(ref this.cacheRuns));
    }

    /// <summary>A send was checked; <paramref name="via"/> is <c>proactive</c>/<c>reply</c>, <paramref name="kind"/> the outbound wire kind.</summary>
    public void Checked(string via, string kind) =>
        this.checkedSends.Add(1, new KeyValuePair<string, object?>("via", via), new KeyValuePair<string, object?>("kind", kind));

    /// <summary>The labels of one check, by kind and status; values without a span are tagged <c>omitted</c>.</summary>
    public void Values(GroundingResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        foreach (var group in result.Spans.GroupBy(span => (span.Kind, span.Status)))
        {
            this.values.Add(
                group.Count(),
                new KeyValuePair<string, object?>("kind", GroundingSpanCodec.KindCode(group.Key.Kind)),
                new KeyValuePair<string, object?>("status", GroundingSpanCodec.StatusCode(group.Key.Status)));
        }

        if (result.Omitted > 0)
        {
            this.values.Add(result.Omitted, new KeyValuePair<string, object?>("kind", "omitted"), new KeyValuePair<string, object?>("status", "omitted"));
        }

        if (result.Partial)
        {
            this.partial.Add(1);
        }
    }

    /// <summary>How long one check took.</summary>
    public void CheckDuration(double milliseconds) => this.checkMs.Record(milliseconds);

    /// <summary>Evidence extraction or a check failed; <paramref name="reason"/> is <c>timeout</c>, <c>exception</c> or <c>check</c>.</summary>
    public void ExtractFailure(string reason) => this.extractFailures.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>A run's evidence was dropped (LRU or TTL).</summary>
    public void CacheEviction() => this.cacheEvictions.Add(1);

    /// <summary>Runs currently cached.</summary>
    public void CacheRuns(int count) => Volatile.Write(ref this.cacheRuns, count);

    /// <inheritdoc />
    public void Dispose() => this.meter.Dispose();
}
