using Cortex.Contained.Agent.Host.History;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Memory;

/// <summary>
/// Erasure step <see cref="ErasureSteps.MemorySources"/> (D3): a memory with some recorded sources inside a purge
/// and some outside is not a dependent; its references to purged (now missing) messages — recorded or inferred —
/// are removed so it keeps only sources that can still be opened. The same applies to memories without recorded
/// sources (missing inferred references) and to dependents the owner kept. Memories whose recorded sources are all
/// gone and that are not kept are dependents and keep their list (they render as deleted). Idempotent: it works
/// from which rows still exist, so a resumed run after a
/// failure (or after a later purge) prunes exactly what is missing. Each removal is one atomic store update, so the
/// step never waits for the consolidation lock while the purge holds the history write lease. Logs counts only.
/// </summary>
public sealed partial class MemorySourcePruneStep : IErasureStep
{
    private readonly IMemoryCreationTimes memories;
    private readonly IMemoryQuarantineSource messages;
    private readonly IMemoryService memoryService;
    private readonly ILogger<MemorySourcePruneStep> logger;

    public MemorySourcePruneStep(
        IMemoryCreationTimes memories,
        IMemoryQuarantineSource messages,
        IMemoryService memoryService,
        ILogger<MemorySourcePruneStep> logger)
    {
        this.memories = memories;
        this.messages = messages;
        this.memoryService = memoryService;
        this.logger = logger;
    }

    /// <inheritdoc />
    public string Name => ErasureSteps.MemorySources;

    /// <inheritdoc />
    public async Task<bool> RunAsync(ErasureTask task, CancellationToken cancellationToken)
    {
        var all = await this.memories.ListCreationTimesAsync(cancellationToken).ConfigureAwait(false);
        var referenced = all.SelectMany(m => m.ReferencedMessageIds).Distinct().ToList();
        if (referenced.Count == 0)
        {
            return true;
        }

        var existing = await this.messages.ReadExistingMessageIdsAsync(referenced, cancellationToken).ConfigureAwait(false);
        var goneIds = referenced.Where(id => !existing.Contains(id)).ToHashSet();
        if (goneIds.Count == 0)
        {
            return true;
        }

        var kept = await this.messages.ReadKeptMemoryIdsAsync(cancellationToken).ConfigureAwait(false);
        var pruned = 0;
        foreach (var memory in all.Where(m => m.ReferencedMessageIds.Any(goneIds.Contains)))
        {
            // Every recorded source gone and not kept by the owner: a dependent, which keeps its list.
            if (memory.RecordedMessageIds.Count > 0 && memory.RecordedMessageIds.All(goneIds.Contains) && !kept.Contains(memory.MemoryId))
            {
                continue;
            }

            var remove = MemorySources.ReferencesTo(memory.ReferencedMessageIds.Where(goneIds.Contains));
            await this.memoryService.RemoveSourcesAsync(memory.MemoryId, remove, cancellationToken).ConfigureAwait(false);
            pruned++;
        }

        this.LogPruned(goneIds.Count, pruned);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Memory source pruning: {Gone} referenced messages are gone, {Pruned} memories pruned")]
    private partial void LogPruned(int gone, int pruned);
}
