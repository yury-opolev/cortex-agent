using Cortex.Contained.Agent.Host.History;

namespace Cortex.Contained.Agent.Host.Memory;

/// <summary>Quarantine windows and owner decisions stored in <c>messages.db</c> (D10).</summary>
public interface IMemoryQuarantineSource
{
    /// <summary>Every recorded quarantine window.</summary>
    Task<IReadOnlyList<QuarantineWindow>> ReadQuarantineWindowsAsync(CancellationToken cancellationToken);

    /// <summary>Memories the owner chose to keep after review.</summary>
    Task<IReadOnlySet<string>> ReadKeptMemoryIdsAsync(CancellationToken cancellationToken);

    /// <summary>Records that the owner kept <paramref name="memoryId"/>.</summary>
    Task RecordKeptMemoryAsync(string memoryId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Every recorded quarantine window with the purge that recorded it.</summary>
    Task<IReadOnlyList<QuarantineWindowRecord>> ReadQuarantineWindowRecordsAsync(CancellationToken cancellationToken);

    /// <summary>Records that the owner kept every memory in <paramref name="memoryIds"/> (one transaction).</summary>
    Task RecordKeptMemoriesAsync(IReadOnlyCollection<string> memoryIds, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>The ids among <paramref name="messageIds"/> whose message rows still exist.</summary>
    Task<IReadOnlySet<long>> ReadExistingMessageIdsAsync(IReadOnlyCollection<long> messageIds, CancellationToken cancellationToken);
}

/// <summary>A quarantined memory and the purge that quarantined it.</summary>
public sealed record QuarantinedMemory(string MemoryId, DateTimeOffset CreatedAt, QuarantineWindowRecord Source);

/// <summary>Creation time and sources of one curated memory.</summary>
public sealed record MemoryCreationTime(string MemoryId, DateTimeOffset CreatedAt, IReadOnlyList<string>? Sources = null)
{
    /// <summary>Row ids of the memory's recorded (<c>msg:</c>) sources; empty when none were recorded.</summary>
    public IReadOnlyList<long> RecordedMessageIds { get; } = MemorySources.RecordedMessageIds(Sources ?? []);

    /// <summary>Row ids of every message the memory references (recorded or inferred).</summary>
    public IReadOnlyList<long> ReferencedMessageIds { get; } = MemorySources.ReferencedMessageIds(Sources ?? []);
}

/// <summary>Lists the creation time of every curated memory.</summary>
public interface IMemoryCreationTimes
{
    /// <summary>All memories with their <c>CreatedAt</c> and sources.</summary>
    Task<IReadOnlyList<MemoryCreationTime>> ListCreationTimesAsync(CancellationToken cancellationToken);
}

/// <summary>
/// D10 / D3: which curated memories a history purge made dependent. A memory with recorded (<c>msg:</c>)
/// sources is quarantined when every recorded message is gone; with some still present it is not (the
/// <c>memory-sources</c> erasure step prunes the purged references). A memory without recorded sources
/// (none, or only <c>inferred:</c>/<c>owner-edit:</c>) keeps the time-window rule: it is quarantined when
/// its <c>CreatedAt</c> falls in a purged time window. Quarantined memories are hidden from
/// <c>memory_search</c>, subagent seeding, consolidation and compaction until the owner keeps or deletes
/// them. They are deleted automatically only when the owner chose that for the purge
/// (<c>DependentMemories = delete</c>, see <c>DependentMemoryErasureStep</c>).
/// </summary>
public sealed class MemoryQuarantine : IDisposable
{
    private readonly IMemoryQuarantineSource source;
    private readonly IMemoryCreationTimes memories;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim decisionLock = new(1, 1);
    private readonly MemoryMcp.Core.Services.IMemoryService? memoryService;

    public MemoryQuarantine(IMemoryQuarantineSource source, IMemoryCreationTimes memories, TimeProvider time, MemoryMcp.Core.Services.IMemoryService? memoryService = null)
    {
        this.source = source;
        this.memories = memories;
        this.time = time;
        this.memoryService = memoryService;
    }

    /// <inheritdoc />
    public void Dispose() => this.decisionLock.Dispose();

    /// <summary>Ids of memories currently quarantined.</summary>
    public async Task<IReadOnlySet<string>> GetQuarantinedIdsAsync(CancellationToken cancellationToken)
    {
        var windows = await this.source.ReadQuarantineWindowsAsync(cancellationToken).ConfigureAwait(false);
        if (windows.Count == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        return await this.InWindowsAsync(windows, includeSourceDependents: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The not-kept memories a purge of <paramref name="purgedMessageIds"/> makes dependent through their
    /// recorded sources: at least one recorded message is in the purge and every other one is already gone.
    /// Call it before or after the rows are deleted; the answer is the same.
    /// </summary>
    public async Task<IReadOnlySet<string>> SourceDependentsAsync(IReadOnlyCollection<long> purgedMessageIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(purgedMessageIds);
        var dependents = new HashSet<string>(StringComparer.Ordinal);
        if (purgedMessageIds.Count == 0)
        {
            return dependents;
        }

        var purged = purgedMessageIds.ToHashSet();
        var kept = await this.source.ReadKeptMemoryIdsAsync(cancellationToken).ConfigureAwait(false);
        var candidates = (await this.memories.ListCreationTimesAsync(cancellationToken).ConfigureAwait(false))
            .Where(m => !kept.Contains(m.MemoryId) && m.RecordedMessageIds.Any(purged.Contains))
            .ToList();
        var others = candidates.SelectMany(m => m.RecordedMessageIds).Where(id => !purged.Contains(id)).Distinct().ToList();
        var existing = others.Count == 0
            ? new HashSet<long>()
            : await this.source.ReadExistingMessageIdsAsync(others, cancellationToken).ConfigureAwait(false);
        foreach (var memory in candidates.Where(m => m.RecordedMessageIds.All(id => purged.Contains(id) || !existing.Contains(id))))
        {
            dependents.Add(memory.MemoryId);
        }

        return dependents;
    }

    /// <summary>
    /// Runs <paramref name="action"/> while holding the lock that serializes every keep and every deletion of
    /// quarantined memories, so a decision made while a deletion is running is applied before or after it, never
    /// halfway. <paramref name="action"/> must not call <see cref="KeepAsync"/> or <see cref="KeepManyAsync"/>.
    /// </summary>
    public async Task<T> WithDecisionLockAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        await this.decisionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await action(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this.decisionLock.Release();
        }
    }

    /// <summary><paramref name="memoryIds"/> without the memories the owner has kept (read fresh).</summary>
    public async Task<IReadOnlyList<string>> WithoutKeptAsync(IReadOnlyCollection<string> memoryIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(memoryIds);
        var kept = await this.source.ReadKeptMemoryIdsAsync(cancellationToken).ConfigureAwait(false);
        return memoryIds.Where(id => !kept.Contains(id)).ToList();
    }

    /// <summary>
    /// How many not-kept memories without recorded sources fall in <paramref name="windows"/> (the time-window
    /// part of the delete confirmation; add <see cref="SourceDependentsAsync"/> for the source part).
    /// </summary>
    public async Task<int> CountInWindowsAsync(IReadOnlyList<QuarantineWindow> windows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(windows);
        return windows.Count == 0 ? 0 : (await this.InWindowsAsync(windows, includeSourceDependents: false, cancellationToken).ConfigureAwait(false)).Count;
    }

    /// <summary>The owner keeps <paramref name="memoryId"/>: it leaves quarantine for good.</summary>
    public Task KeepAsync(string memoryId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(memoryId);
        return this.KeepAndStripAsync(memoryId, cancellationToken);
    }

    private async Task KeepAndStripAsync(string memoryId, CancellationToken cancellationToken)
    {
        await this.WithDecisionLockAsync(
            async ct =>
            {
                await this.source.RecordKeptMemoryAsync(memoryId, this.time.GetUtcNow(), ct).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
        await this.StripGoneSourcesAsync([memoryId], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A kept memory stays visible for good, so its references to deleted messages are dropped (one atomic removal per
    /// memory). Best effort: the next purge's <c>memory-sources</c> step strips whatever is left.
    /// </summary>
    private async Task StripGoneSourcesAsync(IReadOnlyCollection<string> memoryIds, CancellationToken cancellationToken)
    {
        if (this.memoryService is null || memoryIds.Count == 0)
        {
            return;
        }

        try
        {
            var ids = memoryIds.ToHashSet(StringComparer.Ordinal);
            var kept = (await this.memories.ListCreationTimesAsync(cancellationToken).ConfigureAwait(false))
                .Where(m => ids.Contains(m.MemoryId) && m.ReferencedMessageIds.Count > 0)
                .ToList();
            var referenced = kept.SelectMany(m => m.ReferencedMessageIds).Distinct().ToList();
            if (referenced.Count == 0)
            {
                return;
            }

            var existing = await this.source.ReadExistingMessageIdsAsync(referenced, cancellationToken).ConfigureAwait(false);
            foreach (var memory in kept)
            {
                var gone = memory.ReferencedMessageIds.Where(id => !existing.Contains(id)).ToList();
                if (gone.Count > 0)
                {
                    await this.memoryService.RemoveSourcesAsync(memory.MemoryId, MemorySources.ReferencesTo(gone), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The keep decision is recorded; the memory-sources step retries the cleanup.
        }
    }

    /// <summary>Quarantined memories with the latest purge whose window contains each one (the Recall review list).</summary>
    public async Task<IReadOnlyList<QuarantinedMemory>> ListAsync(CancellationToken cancellationToken)
    {
        var records = await this.source.ReadQuarantineWindowRecordsAsync(cancellationToken).ConfigureAwait(false);
        if (records.Count == 0)
        {
            return [];
        }

        var kept = await this.source.ReadKeptMemoryIdsAsync(cancellationToken).ConfigureAwait(false);
        var all = (await this.memories.ListCreationTimesAsync(cancellationToken).ConfigureAwait(false))
            .Where(m => !kept.Contains(m.MemoryId))
            .ToList();
        var gone = await this.GoneAsync(all, cancellationToken).ConfigureAwait(false);
        var result = new List<QuarantinedMemory>();
        foreach (var memory in all)
        {
            QuarantineWindowRecord? source;
            if (memory.RecordedMessageIds.Count == 0)
            {
                source = LatestContaining(records, memory.CreatedAt);
            }
            else if (memory.RecordedMessageIds.All(gone.Contains))
            {
                // Attribution for display: the purge whose window holds it, else the latest purge after it.
                source = LatestContaining(records, memory.CreatedAt)
                    ?? records.Where(r => r.PurgedAt >= memory.CreatedAt).OrderByDescending(r => r.PurgedAt).FirstOrDefault()
                    ?? records.OrderByDescending(r => r.PurgedAt).First();
            }
            else
            {
                source = null;
            }

            if (source is not null)
            {
                result.Add(new QuarantinedMemory(memory.MemoryId, memory.CreatedAt, source));
            }
        }

        return result.OrderByDescending(q => q.CreatedAt).ThenBy(q => q.MemoryId, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Not-kept memories without recorded sources inside the windows recorded by purge <paramref name="erasureId"/>.
    /// The source dependents of that purge are recorded on its erasure task (<see cref="ErasureTask.SourceDependentMemoryIds"/>).
    /// </summary>
    public async Task<IReadOnlySet<string>> InErasureAsync(string erasureId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(erasureId);
        var windows = (await this.source.ReadQuarantineWindowRecordsAsync(cancellationToken).ConfigureAwait(false))
            .Where(r => string.Equals(r.ErasureId, erasureId, StringComparison.Ordinal))
            .Select(r => r.Window)
            .ToList();
        return windows.Count == 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : await this.InWindowsAsync(windows, includeSourceDependents: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Keeps the quarantined members of <paramref name="memoryIds"/> in one transaction; the others are returned as skipped.</summary>
    public async Task<(IReadOnlyList<string> Kept, IReadOnlyList<string> Skipped)> KeepManyAsync(IReadOnlyCollection<string> memoryIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(memoryIds);
        var decision = await this.WithDecisionLockAsync(
            async ct =>
            {
                var quarantined = await this.GetQuarantinedIdsAsync(ct).ConfigureAwait(false);
                var requested = memoryIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
                var keep = requested.Where(quarantined.Contains).ToList();
                var skipped = requested.Where(id => !quarantined.Contains(id)).ToList();
                if (keep.Count > 0)
                {
                    await this.source.RecordKeptMemoriesAsync(keep, this.time.GetUtcNow(), ct).ConfigureAwait(false);
                }

                return ((IReadOnlyList<string>)keep, (IReadOnlyList<string>)skipped);
            },
            cancellationToken).ConfigureAwait(false);
        await this.StripGoneSourcesAsync(decision.Item1, cancellationToken).ConfigureAwait(false);
        return decision;
    }

    private async Task<IReadOnlySet<string>> InWindowsAsync(IReadOnlyList<QuarantineWindow> windows, bool includeSourceDependents, CancellationToken cancellationToken)
    {
        var kept = await this.source.ReadKeptMemoryIdsAsync(cancellationToken).ConfigureAwait(false);
        var all = (await this.memories.ListCreationTimesAsync(cancellationToken).ConfigureAwait(false))
            .Where(m => !kept.Contains(m.MemoryId))
            .ToList();
        var gone = includeSourceDependents
            ? await this.GoneAsync(all, cancellationToken).ConfigureAwait(false)
            : new HashSet<long>();
        return all
            .Where(m => m.RecordedMessageIds.Count == 0
                ? windows.Any(w => w.Contains(m.CreatedAt))
                : includeSourceDependents && m.RecordedMessageIds.All(gone.Contains))
            .Select(m => m.MemoryId)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The recorded message ids of <paramref name="memories"/> whose rows no longer exist.</summary>
    private async Task<IReadOnlySet<long>> GoneAsync(IReadOnlyList<MemoryCreationTime> memories, CancellationToken cancellationToken)
    {
        var recorded = memories.SelectMany(m => m.RecordedMessageIds).Distinct().ToList();
        if (recorded.Count == 0)
        {
            return new HashSet<long>();
        }

        var existing = await this.source.ReadExistingMessageIdsAsync(recorded, cancellationToken).ConfigureAwait(false);
        return recorded.Where(id => !existing.Contains(id)).ToHashSet();
    }

    private static QuarantineWindowRecord? LatestContaining(IReadOnlyList<QuarantineWindowRecord> records, DateTimeOffset instant) =>
        records.Where(r => r.Window.Contains(instant)).OrderByDescending(r => r.PurgedAt).FirstOrDefault();
}
