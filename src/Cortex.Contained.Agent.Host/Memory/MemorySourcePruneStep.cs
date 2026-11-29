using Cortex.Contained.Agent.Host.History;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Memory;

/// <summary>
/// Erasure step <see cref="ErasureSteps.MemorySources"/> (D3): a memory with some recorded sources inside a purge
/// and some outside is not a dependent; its references to purged (now missing) messages are removed so it keeps
/// only sources that can still be opened. Memories whose recorded sources are all gone are dependents and keep
/// their list (they render as deleted). Idempotent: it works from which rows still exist, so a resumed run after a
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
        var recorded = all.SelectMany(m => m.RecordedMessageIds).Distinct().ToList();
        if (recorded.Count == 0)
        {
            return true;
        }

        var existing = await this.messages.ReadExistingMessageIdsAsync(recorded, cancellationToken).ConfigureAwait(false);
        var goneIds = recorded.Where(id => !existing.Contains(id)).ToHashSet();
        if (goneIds.Count == 0)
        {
            return true;
        }

        var pruned = 0;
        foreach (var memory in all.Where(m => m.RecordedMessageIds.Any(goneIds.Contains)))
        {
            // Every recorded source gone: a dependent, which keeps its list.
            if (memory.RecordedMessageIds.All(goneIds.Contains))
            {
                continue;
            }

            var remove = memory.RecordedMessageIds.Where(goneIds.Contains).Select(MemorySources.Message).ToList();
            await this.memoryService.RemoveSourcesAsync(memory.MemoryId, remove, cancellationToken).ConfigureAwait(false);
            pruned++;
        }

        this.LogPruned(goneIds.Count, pruned);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Memory source pruning: {Gone} referenced messages are gone, {Pruned} memories pruned")]
    private partial void LogPruned(int gone, int pruned);
}
