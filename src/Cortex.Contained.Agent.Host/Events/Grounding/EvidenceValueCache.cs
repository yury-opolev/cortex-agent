namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>
/// In-memory evidence values per run (spec §2.1): values extracted from full tool results and owner messages. Never
/// persisted; a restart forgets everything.
/// </summary>
public interface IEvidenceValueCache
{
    /// <summary>Adds the values of tool result <paramref name="evidenceId"/> of <paramref name="run"/>; <paramref name="failed"/> marks the run's evidence incomplete.</summary>
    void AddResult(RunProvenance run, string evidenceId, IReadOnlyList<EvidenceValue> values, bool failed);

    /// <summary>Adds owner-stated values of <paramref name="run"/>.</summary>
    void AddOwner(RunProvenance run, IReadOnlyList<EvidenceValue> values);

    /// <summary>The evidence of <paramref name="scope"/> now.</summary>
    EvidenceSnapshot Snapshot(GroundingScope scope);

    /// <summary>Runs currently cached.</summary>
    int RunCount { get; }

    /// <summary>Drops the evidence of runs on <paramref name="channelId"/> (every run when null), e.g. after a purge erased the messages it came from.</summary>
    void Forget(string? channelId);

    /// <summary>Drops all evidence.</summary>
    void Clear();
}

/// <summary>
/// <see cref="IEvidenceValueCache"/> with caps (values per run, newest results kept), a TTL after last use and an LRU
/// run cap. Evicted runs are remembered (bounded) so a later check of them is <c>partial</c>, never <c>ungrounded</c>.
/// </summary>
public sealed class EvidenceValueCache : IEvidenceValueCache
{
    /// <summary>Evicted run keys remembered at most.</summary>
    internal const int MaxEvictedKeys = 1_024;

    private readonly Func<GroundingOptions> options;
    private readonly TimeProvider time;
    private readonly GroundingMetrics? metrics;
    private readonly Lock gate = new();
    private readonly Dictionary<string, RunEntry> runs = new(StringComparer.Ordinal);
    private readonly HashSet<string> evicted = new(StringComparer.Ordinal);
    private readonly Queue<string> evictedOrder = new();
    private long sequence;

    /// <summary>Creates the cache.</summary>
    public EvidenceValueCache(Func<GroundingOptions> options, TimeProvider time, GroundingMetrics? metrics = null)
    {
        this.options = options;
        this.time = time;
        this.metrics = metrics;
    }

    /// <inheritdoc />
    public int RunCount
    {
        get
        {
            lock (this.gate)
            {
                return this.runs.Count;
            }
        }
    }

    /// <inheritdoc />
    public void Forget(string? channelId)
    {
        lock (this.gate)
        {
            // Evicted (not just removed): a later check of a forgotten run is partial, never ungrounded.
            foreach (var entry in this.runs.Values.Where(entry => channelId is null || string.Equals(entry.ChannelId, channelId, StringComparison.Ordinal)).ToList())
            {
                this.Evict(entry);
            }
        }
    }

    /// <inheritdoc />
    public void Clear() => this.Forget(null);

    /// <inheritdoc />
    public void AddResult(RunProvenance run, string evidenceId, IReadOnlyList<EvidenceValue> values, bool failed)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceId);
        ArgumentNullException.ThrowIfNull(values);
        var opts = this.options();
        lock (this.gate)
        {
            var entry = this.EntryFor(run, opts);
            var kept = values.Count > opts.MaxValuesPerRun ? values.Take(opts.MaxValuesPerRun).ToList() : values;

            // Values dropped by a cap are lost evidence: unmatched values of this run become unchecked.
            entry.Failed |= kept.Count < values.Count;
            entry.Items.Add((++this.sequence, new EvidenceItem(evidenceId, kept)));
            entry.ValueCount += kept.Count;
            entry.Failed |= failed;
            while (entry.ValueCount > opts.MaxValuesPerRun && entry.Items.Count > 1)
            {
                entry.ValueCount -= entry.Items[0].Item.Values.Count;
                entry.Items.RemoveAt(0);
                entry.Failed = true;
            }
        }
    }

    /// <inheritdoc />
    public void AddOwner(RunProvenance run, IReadOnlyList<EvidenceValue> values)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            return;
        }

        var opts = this.options();
        lock (this.gate)
        {
            var entry = this.EntryFor(run, opts);
            entry.Owner.AddRange(values.Take(Math.Max(0, opts.MaxValuesPerRun - entry.Owner.Count)));
        }
    }

    /// <inheritdoc />
    public EvidenceSnapshot Snapshot(GroundingScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var opts = this.options();
        lock (this.gate)
        {
            var now = this.time.GetUtcNow();
            this.Expire(now, opts);
            var matched = this.runs.Values.Where(entry => InScope(entry, scope)).ToList();
            var partial = scope.RunIds.Any(this.evicted.Contains)
                || matched.Any(entry => entry.Failed)
                || (scope.SubagentTaskId is { } taskId && (this.evicted.Contains(SubagentKey(taskId)) || !matched.Exists(entry => IsSubagent(entry, taskId))));
            foreach (var entry in matched)
            {
                entry.LastUsed = now;
            }

            var items = matched.SelectMany(entry => entry.Items).OrderByDescending(item => item.Seq).Select(item => item.Item).ToList();
            var owner = matched.SelectMany(entry => entry.Owner).ToList();
            return new EvidenceSnapshot(items, owner, partial);
        }
    }

    private static string SubagentKey(string taskId) => "subagent:" + taskId;

    private static bool IsSubagent(RunEntry entry, string taskId) =>
        entry.AuthorKind == AuthorKinds.Subagent && string.Equals(entry.AuthorId, taskId, StringComparison.Ordinal);

    private static bool InScope(RunEntry entry, GroundingScope scope) =>
        scope.RunIds.Contains(entry.RunId, StringComparer.Ordinal)
        || (scope.SubagentTaskId is { } taskId && IsSubagent(entry, taskId))
        || (scope.ChannelId is { } channel && string.Equals(entry.ChannelId, channel, StringComparison.Ordinal)
            && entry.CreatedAt >= (scope.ChannelSince ?? DateTimeOffset.MinValue));

    // Must hold the gate.
    private RunEntry EntryFor(RunProvenance run, GroundingOptions opts)
    {
        var now = this.time.GetUtcNow();
        if (this.runs.TryGetValue(run.RunId, out var entry))
        {
            entry.LastUsed = now;
            return entry;
        }

        this.Expire(now, opts);
        while (this.runs.Count >= Math.Max(1, opts.CacheMaxRuns))
        {
            this.Evict(this.runs.Values.MinBy(candidate => candidate.LastUsed)!);
        }

        entry = new RunEntry(run.RunId, run.AuthorKind, run.AuthorId, run.ChannelId, now) { LastUsed = now };
        this.runs[run.RunId] = entry;
        this.metrics?.CacheRuns(this.runs.Count);
        return entry;
    }

    // Must hold the gate.
    private void Expire(DateTimeOffset now, GroundingOptions opts)
    {
        var cutoff = now - TimeSpan.FromHours(opts.CacheTtlHours);
        foreach (var stale in this.runs.Values.Where(entry => entry.LastUsed < cutoff).ToList())
        {
            this.Evict(stale);
        }
    }

    // Must hold the gate.
    private void Evict(RunEntry entry)
    {
        this.runs.Remove(entry.RunId);
        this.Remember(entry.RunId);
        if (entry.AuthorKind == AuthorKinds.Subagent && entry.AuthorId is { } taskId)
        {
            this.Remember(SubagentKey(taskId));
        }

        this.metrics?.CacheEviction();
        this.metrics?.CacheRuns(this.runs.Count);
    }

    // Must hold the gate.
    private void Remember(string key)
    {
        if (!this.evicted.Add(key))
        {
            return;
        }

        this.evictedOrder.Enqueue(key);
        while (this.evictedOrder.Count > MaxEvictedKeys)
        {
            this.evicted.Remove(this.evictedOrder.Dequeue());
        }
    }

    private sealed class RunEntry(string runId, string authorKind, string? authorId, string? channelId, DateTimeOffset createdAt)
    {
        public string RunId { get; } = runId;

        public string AuthorKind { get; } = authorKind;

        public string? AuthorId { get; } = authorId;

        public string? ChannelId { get; } = channelId;

        public DateTimeOffset CreatedAt { get; } = createdAt;

        public DateTimeOffset LastUsed { get; set; }

        public List<(long Seq, EvidenceItem Item)> Items { get; } = [];

        public List<EvidenceValue> Owner { get; } = [];

        public int ValueCount { get; set; }

        public bool Failed { get; set; }
    }
}
