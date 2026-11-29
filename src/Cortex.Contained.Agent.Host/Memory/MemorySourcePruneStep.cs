using Cortex.Contained.Agent.Host.History;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Memory;

/// <summary>
/// Erasure step <see cref="ErasureSteps.MemorySources"/> (D3): a memory with some recorded sources inside a purge
/// and some outside is not a dependent; its references to purged (now missing) messages are removed so it keeps
/// only sources that can still be opened. Memories whose recorded sources are all gone are dependents and keep
/// their list (they render as deleted). Idempotent: it works from which rows still exist, so a resumed run after a
/// failure (or after a later purge) prunes exactly what is missing. Logs counts only.
/// </summary>
public sealed partial class MemorySourcePruneStep : IErasureStep
{
    private readonly IMemoryCreationTimes memories;
    private readonly IMemoryQuarantineSource messages;
    private readonly IMemoryService memoryService;
    private readonly MemoryConsolidationService consolidation;
    private readonly ILogger<MemorySourcePruneStep> logger;

    public MemorySourcePruneStep(
        IMemoryCreationTimes memories,
        IMemoryQuarantineSource messages,
        IMemoryService memoryService,
        MemoryConsolidationService consolidation,
        ILogger<MemorySourcePruneStep> logger)
    {
        this.memories = memories;
        this.messages = messages;
        this.memoryService = memoryService;
        this.consolidation = consolidation;
        this.logger = logger;
    }

    /// <inheritdoc />
    public string Name => ErasureSteps.MemorySources;

    /// <inheritdoc />
    public async Task<bool> RunAsync(ErasureTask task, CancellationToken cancellationToken)
    {
        var recorded = (await this.memories.ListCreationTimesAsync(cancellationToken).ConfigureAwait(false))
            .SelectMany(m => m.RecordedMessageIds)
            .Distinct()
            .ToList();
        if (recorded.Count == 0)
        {
            return true;
        }

        var existing = await this.messages.ReadExistingMessageIdsAsync(recorded, cancellationToken).ConfigureAwait(false);
        var gone = recorded.Where(id => !existing.Contains(id)).Select(MemorySources.Message).ToHashSet(StringComparer.Ordinal);
        if (gone.Count == 0)
        {
            return true;
        }

        var candidates = await this.memoryService.FindWithAnySourceAsync(gone, cancellationToken).ConfigureAwait(false);
        var pruned = 0;
        await this.consolidation.AcquireConsolidationLockAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var memoryId in candidates)
            {
                var memory = await this.memoryService.GetAsync(memoryId, cancellationToken).ConfigureAwait(false);
                if (memory is null)
                {
                    continue;
                }

                var recordedRefs = memory.Sources.Where(s => MemorySources.Parse(s).Kind == MemorySourceKind.Message).ToList();
                if (recordedRefs.All(gone.Contains))
                {
                    continue;
                }

                var remaining = memory.Sources.Where(s => !gone.Contains(s)).ToList();
                await this.memoryService.UpdateAsync(memoryId, null, null, null, remaining, cancellationToken).ConfigureAwait(false);
                pruned++;
            }
        }
        finally
        {
            this.consolidation.ReleaseConsolidationLock();
        }

        this.LogPruned(candidates.Count, pruned);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Memory source pruning: {Candidates} memories referenced purged messages, {Pruned} pruned")]
    private partial void LogPruned(int candidates, int pruned);
}
