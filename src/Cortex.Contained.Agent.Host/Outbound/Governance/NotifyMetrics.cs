using System.Diagnostics.Metrics;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Meter <c>Cortex.Notify</c> (spec §9): counts and enum tags only.</summary>
public sealed class NotifyMetrics : IDisposable
{
    /// <summary>Meter name.</summary>
    public const string MeterName = "Cortex.Notify";

    private readonly Meter meter = new(MeterName);
    private readonly Counter<long> decisions;
    private readonly Counter<long> digests;
    private readonly Histogram<int> digestItems;
    private readonly Counter<long> expired;
    private readonly Counter<long> muteHits;
    private readonly Counter<long> urgent;
    private int queueDepth;

    /// <summary>Creates the instruments.</summary>
    public NotifyMetrics()
    {
        this.decisions = this.meter.CreateCounter<long>("notify.decisions");
        this.digests = this.meter.CreateCounter<long>("notify.digests");
        this.digestItems = this.meter.CreateHistogram<int>("notify.digest_items");
        this.expired = this.meter.CreateCounter<long>("notify.expired");
        this.muteHits = this.meter.CreateCounter<long>("notify.mute_hits");
        this.urgent = this.meter.CreateCounter<long>("notify.urgent");
        this.meter.CreateObservableGauge("notify.queue_depth", () => Volatile.Read(ref this.queueDepth));
    }

    /// <summary>A governance decision (<c>send</c>/<c>queue</c>/<c>suppress</c>) and its reason.</summary>
    public void Decision(string decision, string? reason) =>
        this.decisions.Add(1, new KeyValuePair<string, object?>("decision", decision), new KeyValuePair<string, object?>("reason", reason ?? "none"));

    /// <summary>A digest with <paramref name="items"/> items was sent.</summary>
    public void Digest(int items)
    {
        this.digests.Add(1);
        this.digestItems.Record(items);
    }

    /// <summary>Queued items dropped as expired.</summary>
    public void Expired(int count)
    {
        if (count > 0)
        {
            this.expired.Add(count);
        }
    }

    /// <summary>A mute rule suppressed a send.</summary>
    public void MuteHit(string keyType) => this.muteHits.Add(1, new KeyValuePair<string, object?>("keyType", keyType));

    /// <summary>An urgent send went out.</summary>
    public void Urgent(string reason) => this.urgent.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>Items still queued after a release pass.</summary>
    public void QueueDepth(int depth) => Volatile.Write(ref this.queueDepth, depth);

    /// <inheritdoc />
    public void Dispose() => this.meter.Dispose();
}
