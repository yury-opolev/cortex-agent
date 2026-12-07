using System.Diagnostics.Metrics;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Meter <c>Cortex.Consolidation</c> (spec §8): counts and enum tags only.</summary>
public sealed class ConsolidationMetrics : IDisposable
{
    /// <summary>Meter name.</summary>
    public const string MeterName = "Cortex.Consolidation";

    private readonly Meter meter = new(MeterName);
    private readonly Counter<long> runs;
    private readonly Histogram<double> stepMs;
    private readonly Counter<long> llmCalls;
    private readonly Counter<long> memoriesInvalidated;
    private readonly Counter<long> invalidationsBlocked;
    private readonly Counter<long> digests;
    private readonly Counter<long> proposals;
    private readonly Counter<long> opsDropped;
    private readonly Counter<long> memoryVerify;
    private readonly Counter<long> verifyBlocked;
    private readonly Counter<long> memoryIndex;

    /// <summary>Creates the instruments.</summary>
    public ConsolidationMetrics()
    {
        this.runs = this.meter.CreateCounter<long>("consolidation.runs");
        this.stepMs = this.meter.CreateHistogram<double>("consolidation.step_ms");
        this.llmCalls = this.meter.CreateCounter<long>("consolidation.llm_calls");
        this.memoriesInvalidated = this.meter.CreateCounter<long>("consolidation.memories_invalidated");
        this.invalidationsBlocked = this.meter.CreateCounter<long>("consolidation.invalidations_blocked");
        this.digests = this.meter.CreateCounter<long>("consolidation.digests");
        this.proposals = this.meter.CreateCounter<long>("consolidation.proposals");
        this.opsDropped = this.meter.CreateCounter<long>("consolidation.ops_dropped");
        this.memoryVerify = this.meter.CreateCounter<long>("consolidation.memory_verify");
        this.verifyBlocked = this.meter.CreateCounter<long>("consolidation.verify_blocked");
        this.memoryIndex = this.meter.CreateCounter<long>("consolidation.memory_index");
    }

    /// <summary>A run ended with <paramref name="status"/>.</summary>
    public void Run(string status) => this.runs.Add(1, new KeyValuePair<string, object?>("status", status));

    /// <summary>A step attempt took <paramref name="milliseconds"/>.</summary>
    public void StepDuration(string stepName, double milliseconds) => this.stepMs.Record(milliseconds, new KeyValuePair<string, object?>("step", stepName));

    /// <summary>One LLM call was made by <paramref name="stepName"/>.</summary>
    public void LlmCall(string stepName) => this.llmCalls.Add(1, new KeyValuePair<string, object?>("step", stepName));

    /// <summary>A memory was deleted for <paramref name="reason"/>.</summary>
    public void MemoryInvalidated(string reason) => this.memoriesInvalidated.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>A judged invalidation was refused by <paramref name="guard"/>.</summary>
    public void InvalidationBlocked(string guard) => this.invalidationsBlocked.Add(1, new KeyValuePair<string, object?>("guard", guard));

    /// <summary>A digest maintenance outcome (<c>merged</c>, <c>rewritten</c>, …).</summary>
    public void Digest(string kind) => this.digests.Add(1, new KeyValuePair<string, object?>("kind", kind));

    /// <summary>A proposal reached <paramref name="state"/>.</summary>
    public void Proposal(string risk, string state) =>
        this.proposals.Add(1, new KeyValuePair<string, object?>("risk", risk), new KeyValuePair<string, object?>("state", state));

    /// <summary>A curated op was dropped by <paramref name="rule"/>.</summary>
    public void OpDropped(string rule) => this.opsDropped.Add(1, new KeyValuePair<string, object?>("rule", rule));

    /// <summary>The verify judge returned <paramref name="verdict"/> for a memory of <paramref name="kind"/>.</summary>
    public void MemoryVerify(string verdict, string kind) =>
        this.memoryVerify.Add(1, new KeyValuePair<string, object?>("verdict", verdict), new KeyValuePair<string, object?>("kind", kind));

    /// <summary>A verify change was refused by <paramref name="guard"/> (a <see cref="VerifyGuardNames"/> value).</summary>
    public void VerifyBlocked(string guard) => this.verifyBlocked.Add(1, new KeyValuePair<string, object?>("guard", guard));

    /// <summary>A memory_index run ended with <paramref name="outcome"/> (a <c>MemoryIndexOutcomes</c> value).</summary>
    public void MemoryIndex(string outcome) => this.memoryIndex.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    /// <inheritdoc />
    public void Dispose() => this.meter.Dispose();
}
